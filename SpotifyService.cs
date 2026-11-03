using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AudioTray;

public class SpotifyTrackDetails
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string? AlbumName { get; set; }
}

public class SpotifyService
{
    private static readonly Lazy<SpotifyService> _instance = new(() => new SpotifyService());
    public static SpotifyService Instance => _instance.Value;

    private const string RedirectUri = "http://127.0.0.1:5000/callback";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string BaseApiUrl = "https://api.spotify.com/v1";

    private readonly HttpClient _http = new();
    private readonly ConcurrentDictionary<string, string> _trackIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SpotifyTrackDetails> _trackDetailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _authLock = new(1, 1);

    private string? _accessToken;
    private DateTime _tokenExpiresAtUtc = DateTime.MinValue;

    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => AppSettings.Current.IsSpotifyConnected;

    private SpotifyService() { }

    /// <summary>
    /// Inicia el flujo OAuth2 abriendo el navegador y capturando el código de autorización en local.
    /// </summary>
    public async Task<(bool Success, string Message)> AuthorizeAsync(string clientId, string clientSecret)
    {
        clientId = clientId.Trim();
        clientSecret = clientSecret.Trim();

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
        {
            return (false, "Por favor ingresa tu Client ID y Client Secret.");
        }

        HttpListener? listener = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));

        try
        {
            listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:5000/callback/");
            listener.Start();

            string state = Guid.NewGuid().ToString("N");
            string scopes = Uri.EscapeDataString("user-library-read user-library-modify user-read-playback-state user-read-currently-playing");
            string authUrl = $"{AuthorizeEndpoint}?client_id={Uri.EscapeDataString(clientId)}" +
                             $"&response_type=code" +
                             $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
                             $"&scope={scopes}" +
                             $"&state={state}";

            // Abrir navegador predeterminado
            Process.Start(new ProcessStartInfo
            {
                FileName = authUrl,
                UseShellExecute = true
            });

            // Esperar la redirección en el listener local
            HttpListenerContext context;
            using (cts.Token.Register(() =>
            {
                try { listener.Stop(); } catch { }
            }))
            {
                context = await listener.GetContextAsync();
            }

            var request = context.Request;
            string? code = request.QueryString["code"];
            string? returnedState = request.QueryString["state"];
            string? error = request.QueryString["error"];

            // Enviar respuesta amigable al navegador
            string responseHtml;
            if (!string.IsNullOrEmpty(code))
            {
                responseHtml = @"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'><title>AudioTray - Spotify</title></head>
<body style='background-color:#121212;color:#ffffff;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;'>
  <div style='text-align:center;padding:36px;background:#1e1e1e;border-radius:14px;box-shadow:0 10px 30px rgba(0,0,0,0.6);border:1px solid #333;'>
    <h1 style='color:#1DB954;margin:0 0 12px 0;'>¡Conexión Exitosa!</h1>
    <p style='color:#E2E8F0;font-size:15px;margin:0 0 8px 0;'>AudioTray se ha vinculado correctamente con tu cuenta de Spotify.</p>
    <p style='color:#94A3B8;font-size:13px;margin:0;'>Ya puedes cerrar esta pestaña y volver a AudioTray.</p>
  </div>
</body>
</html>";
            }
            else
            {
                responseHtml = $@"<!DOCTYPE html>
<html>
<head><meta charset='utf-8'><title>AudioTray - Error</title></head>
<body style='background-color:#121212;color:#ffffff;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;'>
  <div style='text-align:center;padding:36px;background:#1e1e1e;border-radius:14px;box-shadow:0 10px 30px rgba(0,0,0,0.6);border:1px solid #ff4444;'>
    <h1 style='color:#ff4444;margin:0 0 12px 0;'>Autorización cancelada</h1>
    <p style='color:#E2E8F0;font-size:15px;'>{error ?? "No se recibió el código de autorización."}</p>
  </div>
</body>
</html>";
            }

            byte[] buffer = Encoding.UTF8.GetBytes(responseHtml);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = buffer.Length;
            await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            context.Response.OutputStream.Close();

            if (string.IsNullOrEmpty(code))
            {
                return (false, error ?? "Autorización rechazada o cancelada.");
            }

            // Intercambiar el código por tokens
            var tokenSuccess = await ExchangeCodeForTokenAsync(clientId, clientSecret, code);
            if (!tokenSuccess)
            {
                return (false, "Error al intercambiar el código con Spotify. Revisa tus credenciales.");
            }

            AppSettings.Current.SpotifyClientId = clientId;
            AppSettings.Current.SpotifyClientSecret = clientSecret;
            AppSettings.Current.Save();

            ConnectionChanged?.Invoke(true);
            return (true, "¡Conectado exitosamente con Spotify!");
        }
        catch (OperationCanceledException)
        {
            return (false, "El tiempo de espera para iniciar sesión expiró (2 minutos).");
        }
        catch (HttpListenerException hlex) when (hlex.ErrorCode == 995 || hlex.ErrorCode == 6)
        {
            return (false, "Operación cancelada.");
        }
        catch (Exception ex)
        {
            return (false, $"Error al conectar con Spotify: {ex.Message}");
        }
        finally
        {
            try { listener?.Close(); } catch { }
        }
    }

    private async Task<bool> ExchangeCodeForTokenAsync(string clientId, string clientSecret, string code)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
            var authHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", authHeader);

            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = RedirectUri
            });

            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return false;

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var atProp))
            {
                _accessToken = atProp.GetString();
                int expiresIn = root.TryGetProperty("expires_in", out var expProp) ? expProp.GetInt32() : 3600;
                _tokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn - 60);

                if (root.TryGetProperty("refresh_token", out var rtProp))
                {
                    AppSettings.Current.SpotifyRefreshToken = rtProp.GetString() ?? string.Empty;
                }
                return true;
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ExchangeCode error: {ex.Message}");
        }
        return false;
    }

    public void Disconnect()
    {
        _accessToken = null;
        _tokenExpiresAtUtc = DateTime.MinValue;
        AppSettings.Current.SpotifyRefreshToken = string.Empty;
        AppSettings.Current.Save();
        _trackIdCache.Clear();
        _trackDetailsCache.Clear();
        ConnectionChanged?.Invoke(false);
    }

    private async Task<string?> GetValidAccessTokenAsync()
    {
        if (_accessToken != null && DateTime.UtcNow < _tokenExpiresAtUtc)
        {
            return _accessToken;
        }

        string refreshToken = AppSettings.Current.SpotifyRefreshToken;
        string clientId = AppSettings.Current.SpotifyClientId;
        string clientSecret = AppSettings.Current.SpotifyClientSecret;

        if (string.IsNullOrEmpty(refreshToken) || string.IsNullOrEmpty(clientId) || string.IsNullOrEmpty(clientSecret))
        {
            return null;
        }

        await _authLock.WaitAsync();
        try
        {
            if (_accessToken != null && DateTime.UtcNow < _tokenExpiresAtUtc)
            {
                return _accessToken;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
            var authHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", authHeader);

            req.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            });

            var resp = await _http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Refresh token failed: {resp.StatusCode}");
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("access_token", out var atProp))
            {
                _accessToken = atProp.GetString();
                int expiresIn = root.TryGetProperty("expires_in", out var expProp) ? expProp.GetInt32() : 3600;
                _tokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn - 60);

                if (root.TryGetProperty("refresh_token", out var newRtProp) && !string.IsNullOrEmpty(newRtProp.GetString()))
                {
                    AppSettings.Current.SpotifyRefreshToken = newRtProp.GetString()!;
                    AppSettings.Current.Save();
                }
                return _accessToken;
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Refresh error: {ex.Message}");
        }
        finally
        {
            _authLock.Release();
        }

        return null;
    }

    public static string CleanTrackTitle(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        // Limpiar sufijos y etiquetas típicas de YouTube/videos musicales: [Official Video], (Audio), (Lyrics), (Video Oficial), etc.
        string cleaned = Regex.Replace(
            text,
            @"\s*[\(\[](official\s*(music\s*)?video|video\s*oficial|visualizer|lyric(s)?|audio\s*oficial|official\s*audio|audio|hd|4k|remastered|live|en\s*vivo|letra)[\)\]]",
            "",
            RegexOptions.IgnoreCase);

        // Si termina con corchetes o paréntesis genéricos al final, limpiarlos
        cleaned = Regex.Replace(cleaned, @"\s*[\(\[][^\)\]]*[\)\]]$", "");

        return cleaned.Trim();
    }

    public static (string CleanArtist, string CleanTitle) PrepareSearchTerms(string? artist, string? title)
    {
        string t = CleanTrackTitle(title ?? string.Empty);
        string a = (artist ?? string.Empty).Trim();

        bool isGenericArtist = string.IsNullOrWhiteSpace(a) ||
            a.Equals("Chrome", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Edge", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Firefox", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Brave", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Opera", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Vivaldi", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("YouTube", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("VLC", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Media Player", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Reproductor", StringComparison.OrdinalIgnoreCase);

        // Si el artista es genérico del navegador/reproductor y el título trae "Artista - Canción"
        if (isGenericArtist && (t.Contains(" - ") || t.Contains(" – ")))
        {
            var parts = t.Split(new[] { " - ", " – " }, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2)
            {
                return (parts[0].Trim(), CleanTrackTitle(parts[1].Trim()));
            }
        }

        return (a, t);
    }

    private static SpotifyTrackDetails? ParseTrackDetails(JsonElement itemEl)
    {
        if (!itemEl.TryGetProperty("id", out var idProp)) return null;
        string id = idProp.GetString() ?? "";
        if (string.IsNullOrEmpty(id)) return null;

        string title = itemEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";

        string artist = "";
        if (itemEl.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array && artistsEl.GetArrayLength() > 0)
        {
            artist = artistsEl[0].TryGetProperty("name", out var aProp) ? aProp.GetString() ?? "" : "";
        }

        string? albumName = null;
        if (itemEl.TryGetProperty("album", out var albumEl) && albumEl.TryGetProperty("name", out var albNameProp))
        {
            albumName = albNameProp.GetString();
        }

        return new SpotifyTrackDetails
        {
            Id = id,
            Title = title,
            Artist = artist,
            AlbumName = albumName
        };
    }

    /// <summary>
    /// Resuelve los detalles completos de Spotify (ID, título, artista) de cualquier medio reproduciendo.
    /// Primero comprueba la reproducción activa directa de Spotify; si no coincide, usa el buscador oficial de Spotify.
    /// </summary>
    public async Task<SpotifyTrackDetails?> ResolveTrackDetailsAsync(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        string key = $"{artist} - {title}".Trim();
        if (_trackDetailsCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            // 1. Consultar /v1/me/player/currently-playing
            using var curReq = new HttpRequestMessage(HttpMethod.Get, $"{BaseApiUrl}/me/player/currently-playing");
            curReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var curResp = await _http.SendAsync(curReq);
            if (curResp.StatusCode == HttpStatusCode.OK)
            {
                var curJson = await curResp.Content.ReadAsStringAsync();
                using var curDoc = JsonDocument.Parse(curJson);
                if (curDoc.RootElement.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object)
                {
                    var playingDetails = ParseTrackDetails(itemEl);
                    if (playingDetails != null && !string.IsNullOrEmpty(playingDetails.Id))
                    {
                        string cleanPlayingTitle = CleanTrackTitle(playingDetails.Title);
                        string cleanInputTitle = CleanTrackTitle(title);

                        // Si el título coincide de forma aproximada o exacta
                        if (string.Equals(playingDetails.Title, title, StringComparison.OrdinalIgnoreCase) ||
                            playingDetails.Title.Contains(title, StringComparison.OrdinalIgnoreCase) ||
                            title.Contains(playingDetails.Title, StringComparison.OrdinalIgnoreCase) ||
                            (!string.IsNullOrEmpty(cleanPlayingTitle) && cleanInputTitle.Contains(cleanPlayingTitle, StringComparison.OrdinalIgnoreCase)) ||
                            (!string.IsNullOrEmpty(cleanInputTitle) && cleanPlayingTitle.Contains(cleanInputTitle, StringComparison.OrdinalIgnoreCase)))
                        {
                            _trackDetailsCache[key] = playingDetails;
                            _trackIdCache[key] = playingDetails.Id;
                            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Resolved via currently-playing: {playingDetails.Id} ('{playingDetails.Title}')");
                            return playingDetails;
                        }

                        // Si la fuente activa es Spotify mismo, usar la pista activa directa
                        if (!string.IsNullOrEmpty(artist) && artist.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
                        {
                            _trackDetailsCache[key] = playingDetails;
                            _trackIdCache[key] = playingDetails.Id;
                            return playingDetails;
                        }
                    }
                }
            }

            // 2. Si no coincide con la reproducción actual, buscar con la Search API de Spotify
            var (searchArtist, searchTitle) = PrepareSearchTerms(artist, title);
            string query = string.IsNullOrWhiteSpace(searchArtist)
                ? searchTitle
                : $"{searchTitle} {searchArtist}".Trim();

            if (!string.IsNullOrWhiteSpace(query))
            {
                var found = await QuerySearchApiAsync(token, query);
                if (found != null)
                {
                    _trackDetailsCache[key] = found;
                    _trackIdCache[key] = found.Id;
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Resolved via Search API: {found.Id} ('{found.Title}' - '{found.Artist}') for query '{query}'");
                    return found;
                }

                // Si no encontró nada con "título artista", intentar buscar solo por título limpio
                if (!string.IsNullOrWhiteSpace(searchArtist) && !string.IsNullOrWhiteSpace(searchTitle))
                {
                    var fallbackFound = await QuerySearchApiAsync(token, searchTitle);
                    if (fallbackFound != null)
                    {
                        _trackDetailsCache[key] = fallbackFound;
                        _trackIdCache[key] = fallbackFound.Id;
                        FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Resolved via Search API fallback: {fallbackFound.Id} for '{searchTitle}'");
                        return fallbackFound;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ResolveTrackDetails error: {ex.Message}");
        }

        return null;
    }

    private async Task<SpotifyTrackDetails?> QuerySearchApiAsync(string token, string query)
    {
        string searchUrl = $"{BaseApiUrl}/search?q={Uri.EscapeDataString(query)}&type=track&limit=1";
        using var searchReq = new HttpRequestMessage(HttpMethod.Get, searchUrl);
        searchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var searchResp = await _http.SendAsync(searchReq);
        if (searchResp.IsSuccessStatusCode)
        {
            var searchJson = await searchResp.Content.ReadAsStringAsync();
            using var searchDoc = JsonDocument.Parse(searchJson);
            if (searchDoc.RootElement.TryGetProperty("tracks", out var tracksEl) &&
                tracksEl.TryGetProperty("items", out var itemsEl) &&
                itemsEl.GetArrayLength() > 0)
            {
                return ParseTrackDetails(itemsEl[0]);
            }
        }
        return null;
    }

    /// <summary>
    /// Resuelve el ID de Spotify de la pista dada.
    /// </summary>
    public async Task<string?> ResolveTrackIdAsync(string? artist, string? title)
    {
        var details = await ResolveTrackDetailsAsync(artist, title);
        return details?.Id;
    }

    /// <summary>
    /// Consulta a la API si la pista está en los favoritos del usuario (Canciones que te gustan).
    /// Utiliza el endpoint oficial unificado /v1/me/library/contains.
    /// </summary>
    public async Task<bool?> CheckIsLikedAsync(string trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            string uri = trackId.StartsWith("spotify:track:") ? trackId : $"spotify:track:{trackId}";
            string url = $"{BaseApiUrl}/me/library/contains?uris={Uri.EscapeDataString(uri)}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var resp = await _http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    bool isLiked = doc.RootElement[0].GetBoolean();
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library/contains result: {isLiked} for {uri}");
                    return isLiked;
                }
            }
            else
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library/contains returned {(int)resp.StatusCode} {resp.StatusCode}, trying legacy fallback");
                string rawId = trackId.Replace("spotify:track:", "");
                string legacyUrl = $"{BaseApiUrl}/me/tracks/contains?ids={Uri.EscapeDataString(rawId)}";
                using var legReq = new HttpRequestMessage(HttpMethod.Get, legacyUrl);
                legReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var legResp = await _http.SendAsync(legReq);
                if (legResp.IsSuccessStatusCode)
                {
                    var json = await legResp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        bool isLiked = doc.RootElement[0].GetBoolean();
                        FlyoutWindow.LogSpotifyDebug($"[SpotifyService] legacy /me/tracks/contains result: {isLiked}");
                        return isLiked;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] CheckIsLiked error: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Agrega o elimina la pista de favoritos en Spotify usando el endpoint /v1/me/library.
    /// Devuelve el nuevo estado de 'liked' si fue exitoso, o null si falló.
    /// </summary>
    public async Task<bool?> ToggleTrackLikedAsync(string trackId, bool currentLiked)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            bool newLikedState = !currentLiked;
            var method = newLikedState ? HttpMethod.Put : HttpMethod.Delete;
            string uri = trackId.StartsWith("spotify:track:") ? trackId : $"spotify:track:{trackId}";
            string url = $"{BaseApiUrl}/me/library?uris={Uri.EscapeDataString(uri)}";

            using var req = new HttpRequestMessage(method, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            var resp = await _http.SendAsync(req);
            if (resp.IsSuccessStatusCode)
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library {method} succeeded -> newLikedState={newLikedState}");
                return newLikedState;
            }
            else
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library {method} returned {(int)resp.StatusCode}, trying legacy fallback");
                string rawId = trackId.Replace("spotify:track:", "");
                string legacyUrl = $"{BaseApiUrl}/me/tracks?ids={Uri.EscapeDataString(rawId)}";
                using var legReq = new HttpRequestMessage(method, legacyUrl);
                legReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var legResp = await _http.SendAsync(legReq);
                if (legResp.IsSuccessStatusCode)
                {
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] legacy /me/tracks {method} succeeded -> newLikedState={newLikedState}");
                    return newLikedState;
                }
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ToggleTrackLiked error: {ex.Message}");
        }

        return null;
    }
}
