using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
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
    public string? ArtworkUrl { get; set; }
    public string? SpotifyUri { get; set; }
    public int Popularity { get; set; }
}

/// <summary>
/// Servicio de integración y reconocimiento de canciones con Spotify Web API.
/// Incorpora el motor de búsqueda por niveles, coincidencia exacta/aproximada y
/// puntuación de álbumes optimizado para radio y medios en vivo.
/// </summary>
public class SpotifyService
{
    private static readonly Lazy<SpotifyService> _instance = new(() => new SpotifyService());
    public static SpotifyService Instance => _instance.Value;

    private const string RedirectUri = "http://127.0.0.1:5000/callback";
    private const string TokenEndpoint = "https://accounts.spotify.com/api/token";
    private const string AuthorizeEndpoint = "https://accounts.spotify.com/authorize";
    private const string BaseApiUrl = "https://api.spotify.com/v1";

    private const int MaxCacheEntries = 200;
    // Spotify Web API limita GET /v1/search a un máximo de 10 elementos por llamada
    internal const int SpotifySearchLimit = 10;

    private static readonly TimeSpan DefaultQuotaExceededCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan LikedCacheTtl = TimeSpan.FromMinutes(3);

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    private readonly ConcurrentDictionary<string, string> _trackIdCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SpotifyTrackDetails> _trackDetailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _negativeSearchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (bool IsLiked, DateTime ExpiresAtUtc)> _likedStatusCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _authLock = new(1, 1);
    private readonly SemaphoreSlim _appTokenLock = new(1, 1);

    // Tokens de usuario (OAuth 2.0 PKCE / Authorization Code)
    private string? _accessToken;
    private DateTime _tokenExpiresAtUtc = DateTime.MinValue;

    // Token de aplicación (Client Credentials Flow)
    private string? _appAccessToken;
    private DateTime _appTokenExpiresAtUtc = DateTime.MinValue;

    // Circuit breaker para 429 / QUOTA_EXCEEDED
    private DateTime _apiBlockedUntilUtc = DateTime.MinValue;
    private bool _isQuotaExceededBlock = false;

    public event Action<bool>? ConnectionChanged;

    public bool IsConnected => AppSettings.Current.IsSpotifyConnected;

    public bool IsApiRateLimited => DateTime.UtcNow < _apiBlockedUntilUtc;

    public bool IsQuotaExceeded => IsApiRateLimited && _isQuotaExceededBlock;

    public bool CanRecognizeTracks => IsConnected || (!string.IsNullOrWhiteSpace(AppSettings.Current.SpotifyClientId) && !string.IsNullOrWhiteSpace(AppSettings.Current.SpotifyClientSecret));

    private SpotifyService() { }

    private bool IsApiBlocked()
    {
        return DateTime.UtcNow < _apiBlockedUntilUtc;
    }

    private async Task HandleRateLimitResponseAsync(HttpResponseMessage response, string context)
    {
        TimeSpan delay = DefaultRateLimitCooldown;
        if (response.Headers.RetryAfter?.Delta is TimeSpan retryDelta && retryDelta > TimeSpan.Zero)
        {
            delay = retryDelta;
        }
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset retryDate)
        {
            var diff = retryDate - DateTimeOffset.UtcNow;
            if (diff > TimeSpan.Zero) delay = diff;
        }

        bool isQuotaExceeded = false;
        try
        {
            string body = await response.Content.ReadAsStringAsync();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var errEl) &&
                    errEl.TryGetProperty("reason", out var reasonProp) &&
                    string.Equals(reasonProp.GetString(), "QUOTA_EXCEEDED", StringComparison.OrdinalIgnoreCase))
                {
                    isQuotaExceeded = true;
                }
            }
        }
        catch { }

        if (isQuotaExceeded)
        {
            _isQuotaExceededBlock = true;
            if (delay < DefaultQuotaExceededCooldown) delay = DefaultQuotaExceededCooldown;
            _apiBlockedUntilUtc = DateTime.UtcNow.Add(delay);
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] QUOTA_EXCEEDED (429) in {context}. Pausing Spotify API calls for {delay.TotalMinutes:F1} min.");
        }
        else
        {
            _isQuotaExceededBlock = false;
            if (delay < TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);
            if (delay > TimeSpan.FromMinutes(10)) delay = TimeSpan.FromMinutes(10);
            _apiBlockedUntilUtc = DateTime.UtcNow.Add(delay);
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Rate limited (429) in {context}. Pausing Spotify API calls for {delay.TotalSeconds:F0}s.");
        }
    }

    #region Client Credentials (App Token para Búsqueda y Reconocimiento)

    /// <summary>
    /// Obtiene un access_token de aplicación mediante Client Credentials Flow.
    /// Utiliza el Client ID y Client Secret configurados por el usuario para AudioTray.
    /// </summary>
    public async Task<string?> GetAppAccessTokenAsync(bool forceRefresh = false)
    {
        if (!forceRefresh && _appAccessToken != null && DateTime.UtcNow < _appTokenExpiresAtUtc)
        {
            return _appAccessToken;
        }

        await _appTokenLock.WaitAsync();
        try
        {
            if (!forceRefresh && _appAccessToken != null && DateTime.UtcNow < _appTokenExpiresAtUtc)
            {
                return _appAccessToken;
            }

            string clientId = AppSettings.Current.SpotifyClientId?.Trim() ?? string.Empty;
            string clientSecret = AppSettings.Current.SpotifyClientSecret?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
            {
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
            var authHeader = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", authHeader);

            req.Content = new FormUrlEncodedContent(new[]
            {
                new KeyValuePair<string, string>("grant_type", "client_credentials")
            });

            var resp = await _http.SendAsync(req);
            if ((int)resp.StatusCode == 429)
            {
                await HandleRateLimitResponseAsync(resp, "client_credentials");
                return null;
            }
            if (!resp.IsSuccessStatusCode)
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Client credentials token failed: {resp.StatusCode}");
                return null;
            }

            var json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("access_token", out var tokenProp))
            {
                string token = tokenProp.GetString() ?? "";
                int expiresIn = doc.RootElement.TryGetProperty("expires_in", out var expProp) ? expProp.GetInt32() : 3600;

                _appAccessToken = token;
                _appTokenExpiresAtUtc = DateTime.UtcNow.AddSeconds(Math.Max(expiresIn - 60, 60));
                return _appAccessToken;
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] GetAppAccessToken error: {ex.Message}");
        }
        finally
        {
            _appTokenLock.Release();
        }

        return null;
    }

    public void InvalidateAppToken()
    {
        _appAccessToken = null;
        _appTokenExpiresAtUtc = DateTime.MinValue;
    }

    private async Task<(string Token, bool IsUserToken)?> ResolveSearchAccessTokenAsync(
        bool forceRefreshAppToken = false,
        bool skipUserToken = false)
    {
        if (IsApiBlocked()) return null;

        // Si el usuario ya está conectado, reutilizar su token activo en lugar de mantener
        // un segundo token por Client Credentials en el mismo Client ID / cuota.
        if (!skipUserToken && IsConnected)
        {
            var userToken = await GetValidAccessTokenAsync();
            if (!string.IsNullOrWhiteSpace(userToken))
            {
                return (userToken, true);
            }
        }

        // Fallback a Client Credentials cuando no hay sesión de usuario o el token de usuario falló.
        var appToken = await GetAppAccessTokenAsync(forceRefresh: forceRefreshAppToken);
        if (!string.IsNullOrWhiteSpace(appToken))
        {
            return (appToken, false);
        }

        return null;
    }

    #endregion

    #region User OAuth2 Authorization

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
        _apiBlockedUntilUtc = DateTime.MinValue;
        _isQuotaExceededBlock = false;
        AppSettings.Current.SpotifyRefreshToken = string.Empty;
        AppSettings.Current.Save();
        _trackIdCache.Clear();
        _trackDetailsCache.Clear();
        _negativeSearchCache.Clear();
        _likedStatusCache.Clear();
        ConnectionChanged?.Invoke(false);
    }

    private async Task<string?> GetValidAccessTokenAsync()
    {
        if (_accessToken != null && DateTime.UtcNow < _tokenExpiresAtUtc)
        {
            return _accessToken;
        }

        string refreshToken = AppSettings.Current.SpotifyRefreshToken;
        string clientId = AppSettings.Current.SpotifyClientId?.Trim() ?? string.Empty;
        string clientSecret = AppSettings.Current.SpotifyClientSecret?.Trim() ?? string.Empty;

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
            if ((int)resp.StatusCode == 429)
            {
                await HandleRateLimitResponseAsync(resp, "refresh_token");
                return null;
            }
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

    #endregion

    #region Algoritmos de Limpieza, Normalización y Coincidencia Inteligente (Enfoque Radio)

    /// <summary>
    /// Limpia etiquetas típicas de transmisiones, emisiones de radio y YouTube:
    /// [Official Video], (Audio), (Lyrics), (Radio Edit), (Remastered), etc.
    /// </summary>
    public static string CleanMusicText(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        string cleaned = Regex.Replace(input, @"\[.*?\]", "");
        cleaned = Regex.Replace(
            cleaned,
            @"(?i)\((?:official\s*(?:video|audio|music\s*video)?|radio\s*edit|remastered.*?|lyric\s*video|visualizer|album\s*version|original\s*mix)\)",
            "");
        cleaned = Regex.Replace(cleaned, @"\s+", " ");
        return cleaned.Trim();
    }

    /// <summary>
    /// Extrae el artista principal en colaboraciones ("Lady Gaga & Bruno Mars", "Artist feat. Other").
    /// Protege nombres como "AC/DC".
    /// </summary>
    public static string ExtractPrimaryArtist(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) return string.Empty;

        string protectedArtist = Regex.Replace(rawArtist, @"(?i)\bAC/DC\b", "AC__DC");
        var parts = Regex.Split(
            protectedArtist,
            @"(?i)\s*(?:,|&|\+|;|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b|\bcon\b|\bx\b|\bvs\.?\b|/|\bwith\b)\s*");

        string primary = parts.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? rawArtist;
        primary = primary.Replace("AC__DC", "AC/DC").Trim();
        return string.IsNullOrWhiteSpace(primary) ? rawArtist.Trim() : primary;
    }

    /// <summary>
    /// Extrae el título nuclear de una canción removiendo subtítulos de remix, colaboraciones y ediciones.
    /// </summary>
    public static string ExtractCoreTitle(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return string.Empty;

        string t = Regex.Replace(
            rawTitle,
            @"(?i)\s*[\(\[](?:feat\.?|ft\.?|featuring|with|con)\b[^\)\]]*[\)\]]",
            "");

        t = Regex.Replace(
            t,
            @"(?i)\s*[\(\[](?:official|radio\s*edit|remaster|video|audio|lyric|live|acoustic|version|original|clean|dirty|explicit|edit|single|album|short|extended|7""|12""|19\d\d|20\d\d)[^\)\]]*[\)\]]",
            "");

        t = Regex.Replace(t, @"(?i)\s+(?:feat\.?|ft\.?|featuring)\s+.*$", "").Trim();

        string[] sep = { " - ", " – ", " — " };
        foreach (var s in sep)
        {
            if (t.Contains(s))
            {
                int idx = t.IndexOf(s, StringComparison.Ordinal);
                string before = t.Substring(0, idx).Trim();
                string after = t.Substring(idx + s.Length).Trim();
                if (!string.IsNullOrEmpty(before) &&
                    Regex.IsMatch(after, @"(?i)remix|extended|mix|version|edit|remaster|live|acoustic|radio|explicit|clean|mono|stereo|19\d\d|20\d\d"))
                {
                    t = before;
                }
            }
        }

        return string.IsNullOrWhiteSpace(t) ? rawTitle.Trim() : t;
    }

    /// <summary>
    /// Normalización fonética y ortográfica para comparación robusta:
    /// Descompone acentos/diacríticos (Form D), elimina puntuación, normaliza comillas y apóstrofes.
    /// </summary>
    public static string NormalizeForMatch(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string normalized = raw.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        string res = sb.ToString();
        res = res.Replace('’', '\'')
                 .Replace('‘', '\'')
                 .Replace('`', '\'')
                 .Replace('´', '\'')
                 .Replace('“', '"')
                 .Replace('”', '"')
                 .ToLowerInvariant()
                 .Replace("p!nk", "pink")
                 .Replace('$', 's')
                 .Replace("'", "")
                 .Replace(".", "");

        res = Regex.Replace(res, @"[^a-z0-9\s]", " ");
        res = Regex.Replace(res, @"\s+", " ");
        return res.Trim();
    }

    /// <summary>
    /// Normaliza gerundios y modismos en inglés ('livin' -> 'living', 'til' -> 'till', etc.).
    /// </summary>
    private static string NormalizeGerunds(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm)) return string.Empty;

        var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (w == "til") words[i] = "till";
            else if (w == "em") words[i] = "them";
            else if (w == "n") words[i] = "and";
            else if (w.Length >= 5 && w.EndsWith("in") && !w.EndsWith("ain") && !w.EndsWith("oin"))
            {
                words[i] = w + "g";
            }
        }
        return string.Join(" ", words);
    }

    private static bool TitlesEquivalent(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;

        string ga = NormalizeGerunds(a);
        string gb = NormalizeGerunds(b);
        if (string.Equals(ga, gb, StringComparison.Ordinal)) return true;

        string ca = ga.Replace(" ", "");
        string cb = gb.Replace(" ", "");
        return ca.Length >= 3 && string.Equals(ca, cb, StringComparison.Ordinal);
    }

    private static List<string> SplitArtistTokens(string rawArtist)
    {
        if (string.IsNullOrWhiteSpace(rawArtist)) return new List<string>();

        string protectedArtist = Regex.Replace(rawArtist, @"(?i)\bAC/DC\b", "AC__DC");
        var parts = Regex.Split(
            protectedArtist,
            @"(?i)\s*(?:,|&|\+|;|\bfeat\.?\b|\bft\.?\b|\bfeaturing\b|\bcon\b|\bx\b|\bvs\.?\b|/|\bwith\b)\s*");

        var tokens = new List<string>();
        foreach (var p in parts)
        {
            string norm = NormalizeForMatch(p.Replace("AC__DC", "AC/DC"));
            if (!string.IsNullOrEmpty(norm)) tokens.Add(norm);
        }
        return tokens;
    }

    public static bool ArtistMatches(string candidateArtist, string queryArtist)
    {
        string c = NormalizeForMatch(candidateArtist);
        string q = NormalizeForMatch(queryArtist);
        if (string.IsNullOrEmpty(c) || string.IsNullOrEmpty(q)) return false;
        if (c == q) return true;

        string cNoSpaces = c.Replace(" ", "");
        string qNoSpaces = q.Replace(" ", "");
        if (cNoSpaces.Length >= 4 && cNoSpaces == qNoSpaces) return true;

        string cNoThe = c.StartsWith("the ") ? c.Substring(4).Trim() : c;
        string qNoThe = q.StartsWith("the ") ? q.Substring(4).Trim() : q;
        if (cNoThe.Length >= 3 && cNoThe == qNoThe) return true;

        var qTokens = SplitArtistTokens(queryArtist);
        var noiseWords = new HashSet<string>(StringComparer.Ordinal)
        {
            "the", "dj", "mc", "los", "las", "el", "la", "and", "y", "con", "with"
        };

        foreach (var tok in qTokens)
        {
            string tokNoThe = tok.StartsWith("the ") ? tok.Substring(4).Trim() : tok;
            if (c == tok || (tokNoThe.Length >= 3 && cNoThe == tokNoThe)) return true;

            string tokNoSpaces = tokNoThe.Replace(" ", "");
            if (tokNoSpaces.Length >= 4 && cNoThe.Replace(" ", "") == tokNoSpaces) return true;

            var cWords = c.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var tokWords = tok.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();

            var meaningfulTok = tokWords.Where(w => !noiseWords.Contains(w)).ToHashSet();
            var meaningfulC = cWords.Where(w => !noiseWords.Contains(w)).ToHashSet();

            if (meaningfulTok.Count > 0 && cWords.IsSupersetOf(meaningfulTok)) return true;
            if (meaningfulC.Count > 0 && tokWords.IsSupersetOf(meaningfulC)) return true;
        }

        return false;
    }

    private static bool MatchesPair(JsonElement trackEl, string queryTitle, string? queryArtist)
    {
        string normQueryTitle = NormalizeForMatch(queryTitle);
        if (string.IsNullOrEmpty(normQueryTitle)) return false;

        string rawCandidateTitle = trackEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
        string normCandidateTitle = NormalizeForMatch(rawCandidateTitle);
        if (string.IsNullOrEmpty(normCandidateTitle)) return false;

        string strippedCandidateTitle = NormalizeForMatch(
            ExtractCoreTitle(
                Regex.Replace(
                    Regex.Replace(rawCandidateTitle.Split(new[] { " - " }, StringSplitOptions.None)[0], @"\([^)]*\)", ""),
                    @"\[[^\]]*\]", "")));

        string strippedQueryTitle = NormalizeForMatch(
            ExtractCoreTitle(
                Regex.Replace(
                    Regex.Replace(queryTitle.Split(new[] { " - " }, StringSplitOptions.None)[0], @"\([^)]*\)", ""),
                    @"\[[^\]]*\]", "")));

        string coreCandidateTitle = NormalizeForMatch(ExtractCoreTitle(rawCandidateTitle));
        string coreQueryTitle = NormalizeForMatch(ExtractCoreTitle(queryTitle));

        bool artistVerified = false;
        if (!string.IsNullOrWhiteSpace(queryArtist))
        {
            if (trackEl.TryGetProperty("artists", out var artistsEl) && artistsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var aEl in artistsEl.EnumerateArray())
                {
                    string candidateArtistName = aEl.TryGetProperty("name", out var aNameProp) ? aNameProp.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(candidateArtistName) && ArtistMatches(candidateArtistName, queryArtist))
                    {
                        artistVerified = true;
                        break;
                    }
                }
            }
            if (!artistVerified) return false;
        }

        bool exactOrStrippedTitleMatch =
            TitlesEquivalent(normCandidateTitle, normQueryTitle) ||
            TitlesEquivalent(strippedCandidateTitle, normQueryTitle) ||
            TitlesEquivalent(normCandidateTitle, strippedQueryTitle) ||
            TitlesEquivalent(normCandidateTitle, coreQueryTitle) ||
            TitlesEquivalent(coreCandidateTitle, normQueryTitle) ||
            TitlesEquivalent(coreCandidateTitle, coreQueryTitle) ||
            TitlesEquivalent(strippedCandidateTitle, coreQueryTitle) ||
            TitlesEquivalent(coreCandidateTitle, strippedQueryTitle) ||
            (!string.IsNullOrEmpty(strippedCandidateTitle) && TitlesEquivalent(strippedCandidateTitle, strippedQueryTitle));

        if (exactOrStrippedTitleMatch) return true;

        // Cuando no hay artista especificado, comprobar si el string único de búsqueda contiene tanto el título como el artista
        if (string.IsNullOrWhiteSpace(queryArtist))
        {
            if (trackEl.TryGetProperty("artists", out var artistsArray) &&
                artistsArray.ValueKind == JsonValueKind.Array &&
                strippedCandidateTitle.Length >= 3 &&
                normQueryTitle.Contains(strippedCandidateTitle))
            {
                foreach (var aEl in artistsArray.EnumerateArray())
                {
                    string cArtist = NormalizeForMatch(aEl.TryGetProperty("name", out var aNameProp) ? aNameProp.GetString() ?? "" : "");
                    if (cArtist.Length >= 3 && normQueryTitle.Contains(cArtist))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Si el artista está verificado, admitir variaciones sutiles de título o cortes de emisión de radio
        if (artistVerified)
        {
            string cBase = !string.IsNullOrEmpty(strippedCandidateTitle) ? strippedCandidateTitle : normCandidateTitle;
            string qBase = !string.IsNullOrEmpty(strippedQueryTitle) ? strippedQueryTitle : normQueryTitle;

            if (cBase.Length >= 4 && qBase.Length >= 4)
            {
                if (cBase.StartsWith(qBase + " ") || qBase.StartsWith(cBase + " ") ||
                    cBase.EndsWith(" " + qBase) || qBase.EndsWith(" " + cBase))
                {
                    return true;
                }
            }

            var stopWords = new HashSet<string>(StringComparer.Ordinal)
            {
                "the", "a", "an", "of", "in", "on", "to", "for", "and", "or", "de", "la", "el", "en", "y"
            };

            var cWords = NormalizeGerunds(cBase).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 2 && !stopWords.Contains(w)).ToHashSet();
            var qWords = NormalizeGerunds(qBase).Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 2 && !stopWords.Contains(w)).ToHashSet();

            if (cWords.Count > 0 && qWords.Count > 0)
            {
                var smaller = cWords.Count <= qWords.Count ? cWords : qWords;
                var larger = cWords.Count <= qWords.Count ? qWords : cWords;
                if (smaller.Count >= 2 && larger.IsSupersetOf(smaller))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static bool IsExactOrCloseMatch(JsonElement trackEl, string cleanTitle, string? cleanArtist)
    {
        if (MatchesPair(trackEl, cleanTitle, cleanArtist)) return true;

        // Manejar estaciones de radio que transmiten en orden invertido "Título - Artista"
        if (!string.IsNullOrWhiteSpace(cleanArtist) && MatchesPair(trackEl, cleanArtist, cleanTitle))
        {
            return true;
        }

        // Manejar metadatos de 3 partes (ej. "Emisora - Artista - Canción")
        string[] sep = { " - ", " – ", " — " };
        foreach (var s in sep)
        {
            if (cleanTitle.Contains(s))
            {
                int idx = cleanTitle.IndexOf(s, StringComparison.Ordinal);
                string subFirst = cleanTitle.Substring(0, idx).Trim();
                string subSecond = cleanTitle.Substring(idx + s.Length).Trim();
                if (!string.IsNullOrEmpty(subFirst) && !string.IsNullOrEmpty(subSecond))
                {
                    if (MatchesPair(trackEl, subSecond, subFirst)) return true;
                    if (MatchesPair(trackEl, subFirst, subSecond)) return true;
                    if (!string.IsNullOrWhiteSpace(cleanArtist) && MatchesPair(trackEl, subFirst, cleanArtist)) return true;
                }
            }
        }

        return false;
    }

    private static int ComputeTrackScore(JsonElement trackEl, string cleanTitle, string? cleanArtist)
    {
        int score = trackEl.TryGetProperty("popularity", out var popProp) ? popProp.GetInt32() : 0;

        string trackName = trackEl.TryGetProperty("name", out var nameProp) ? nameProp.GetString() ?? "" : "";
        string normCandidateTitle = NormalizeForMatch(trackName);
        string normQueryTitle = NormalizeForMatch(cleanTitle);

        // Bonificación por coincidencia exacta de título
        if (normCandidateTitle == normQueryTitle)
        {
            score += 60;
        }

        // Priorizar álbumes de estudio oficiales ("album") y singles oficiales sobre compilaciones
        string albumType = "";
        if (trackEl.TryGetProperty("album", out var albumEl) &&
            albumEl.TryGetProperty("album_type", out var typeProp))
        {
            albumType = typeProp.GetString()?.ToLowerInvariant() ?? "";
        }

        score += albumType switch
        {
            "album" => 25,
            "single" => 20,
            "compilation" => 5,
            _ => 0
        };

        string lowerTrackName = trackName.ToLowerInvariant();
        string lowerCleanTitle = cleanTitle.ToLowerInvariant();

        // Penalización de versiones (remix/live/acoustic) si la búsqueda original no las pidió
        string[] versionKeywords =
        {
            "remix", "extended", "live", "acoustic", "instrumental",
            "slowed", "sped up", "club mix", "radio mix", "vip mix",
            "dub mix", "edit version", "dance mix"
        };
        foreach (var kw in versionKeywords)
        {
            if (lowerTrackName.Contains(kw) && !lowerCleanTitle.Contains(kw))
            {
                score -= 50;
            }
        }

        // Penalización severa para karaoke, tributos y covers de imitación
        string[] noiseKeywords =
        {
            "karaoke", "tribute", "cover", "originally performed", "made famous by",
            "in the style of", "originally by", "parody", "backing track", "instrumental version",
            "tribute band", "play along", "demonstration"
        };
        foreach (var kw in noiseKeywords)
        {
            if (lowerTrackName.Contains(kw) && !lowerCleanTitle.Contains(kw))
            {
                score -= 100;
            }
        }

        // Bonificación por coincidencia exacta o cercana del nombre de artista
        if (!string.IsNullOrWhiteSpace(cleanArtist) &&
            trackEl.TryGetProperty("artists", out var artistsEl) &&
            artistsEl.ValueKind == JsonValueKind.Array)
        {
            bool exactArtistMatched = false;
            foreach (var aEl in artistsEl.EnumerateArray())
            {
                string aName = aEl.TryGetProperty("name", out var aNameProp) ? aNameProp.GetString() ?? "" : "";
                if (NormalizeForMatch(aName) == NormalizeForMatch(cleanArtist))
                {
                    exactArtistMatched = true;
                    break;
                }
            }
            if (exactArtistMatched)
            {
                score += 45;
            }
        }

        return score;
    }

    private static JsonElement? SelectBestAlbumPrioritizedTrack(
        JsonElement itemsEl,
        string cleanTitle,
        string? cleanArtist)
    {
        if (itemsEl.ValueKind != JsonValueKind.Array || itemsEl.GetArrayLength() == 0) return null;

        JsonElement? bestCandidate = null;
        int bestScore = int.MinValue;

        foreach (var candidate in itemsEl.EnumerateArray())
        {
            if (!IsExactOrCloseMatch(candidate, cleanTitle, cleanArtist)) continue;

            int score = ComputeTrackScore(candidate, cleanTitle, cleanArtist);
            if (score > bestScore)
            {
                bestCandidate = candidate;
                bestScore = score;
            }
        }

        return bestCandidate;
    }

    public static (string CleanArtist, string CleanTitle) PrepareSearchTerms(string? artist, string? title)
    {
        string t = CleanMusicText(title ?? string.Empty);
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
                return (parts[0].Trim(), CleanMusicText(parts[1].Trim()));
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
        string? artworkUrl = null;
        if (itemEl.TryGetProperty("album", out var albumEl))
        {
            if (albumEl.TryGetProperty("name", out var albNameProp))
            {
                albumName = albNameProp.GetString();
            }

            if (albumEl.TryGetProperty("images", out var imagesEl) &&
                imagesEl.ValueKind == JsonValueKind.Array &&
                imagesEl.GetArrayLength() > 0)
            {
                artworkUrl = imagesEl[0].TryGetProperty("url", out var urlProp) ? urlProp.GetString() : null;
            }
        }

        string trackUri = itemEl.TryGetProperty("uri", out var uriProp)
            ? uriProp.GetString() ?? $"spotify:track:{id}"
            : $"spotify:track:{id}";

        int popularity = itemEl.TryGetProperty("popularity", out var popProp) ? popProp.GetInt32() : 0;

        return new SpotifyTrackDetails
        {
            Id = id,
            Title = title,
            Artist = artist,
            AlbumName = albumName,
            ArtworkUrl = artworkUrl,
            SpotifyUri = trackUri,
            Popularity = popularity
        };
    }

    #endregion

    #region Reconocimiento y Búsqueda de Canciones en Spotify (4 Niveles)

    private static string BuildCacheKey(string? artist, string title)
    {
        return $"{artist?.Trim().ToLowerInvariant()}_{title.Trim().ToLowerInvariant()}";
    }

    public SpotifyTrackDetails? GetCachedResult(string? artist, string title)
    {
        string key = BuildCacheKey(artist, title);
        return _trackDetailsCache.TryGetValue(key, out var details) ? details : null;
    }

    public async Task<string?> FetchAlbumArtAsync(string? artist, string title)
    {
        var details = await ResolveTrackDetailsAsync(artist, title);
        return details?.ArtworkUrl;
    }

    /// <summary>
    /// Resuelve los detalles completos de Spotify (ID, título, artista, carátula) de cualquier medio reproduciendo.
    /// Primero comprueba la reproducción activa directa de Spotify (si el usuario está conectado);
    /// si no coincide, utiliza el buscador oficial de Spotify con el motor de 4 niveles y puntuación de radio.
    /// </summary>
    /// <summary>
    /// Consulta directamente /v1/me/player/currently-playing para obtener la pista exacta que Spotify está reproduciendo actualmente.
    /// </summary>
    public async Task<SpotifyTrackDetails?> GetCurrentlyPlayingTrackAsync()
    {
        if (!IsConnected || IsApiBlocked()) return null;
        string? userToken = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(userToken)) return null;

        try
        {
            using var curReq = new HttpRequestMessage(HttpMethod.Get, $"{BaseApiUrl}/me/player/currently-playing");
            curReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userToken);

            var curResp = await _http.SendAsync(curReq);
            if ((int)curResp.StatusCode == 429)
            {
                await HandleRateLimitResponseAsync(curResp, "currently-playing");
                return null;
            }
            if (curResp.StatusCode == HttpStatusCode.OK)
            {
                var curJson = await curResp.Content.ReadAsStringAsync();
                using var curDoc = JsonDocument.Parse(curJson);
                if (curDoc.RootElement.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object)
                {
                    var playingDetails = ParseTrackDetails(itemEl);
                    if (playingDetails != null && !string.IsNullOrEmpty(playingDetails.Id))
                    {
                        return playingDetails;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] GetCurrentlyPlayingTrackAsync error: {ex.Message}");
        }
        return null;
    }

    private static bool IsNonMusicOrGenericTitle(string cleanTitle)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle) || cleanTitle.Length < 2) return true;
        return cleanTitle.Equals("Advertisement", StringComparison.OrdinalIgnoreCase) ||
               cleanTitle.Equals("Spotify", StringComparison.OrdinalIgnoreCase) ||
               cleanTitle.Equals("Publicidad", StringComparison.OrdinalIgnoreCase) ||
               cleanTitle.Equals("Anuncio", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Resuelve los detalles completos de una pista (ID oficial de Spotify y URL de carátula en alta resolución).
    /// Si isSpotifySource es true, se prioriza la reproducción activa y se omite la búsqueda global para evitar
    /// discrepancias de versión que causan falsos negativos en favoritos.
    /// </summary>
    public async Task<SpotifyTrackDetails?> ResolveTrackDetailsAsync(string? artist, string? title, bool isSpotifySource = false)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        string cacheKey = BuildCacheKey(artist, title);
        if (_trackDetailsCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        // Si la fuente del audio es la propia aplicación de Spotify:
        if (isSpotifySource)
        {
            if (IsConnected && !IsApiBlocked())
            {
                var curPlaying = await GetCurrentlyPlayingTrackAsync();
                if (curPlaying != null && !string.IsNullOrEmpty(curPlaying.Id))
                {
                    SaveToCache(cacheKey, curPlaying);
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Spotify source exact match via currently-playing: {curPlaying.Id} ('{curPlaying.Title}')");
                    return curPlaying;
                }
            }

            // Cuando el audio viene de Spotify y la API no tiene la pista activa o no está conectada,
            // NO se debe ejecutar la búsqueda dinámica global del catálogo, ya que puede resolver un ID
            // distinto (single, remasterización, reedición) que rompería la comprobación de canciones favoritas.
            FlyoutWindow.LogSpotifyDebug("[SpotifyService] Spotify source active: skipping global search to avoid track ID mismatch.");
            return null;
        }

        if (_negativeSearchCache.TryGetValue(cacheKey, out var negativeExpiresAt))
        {
            if (DateTime.UtcNow < negativeExpiresAt)
            {
                return null;
            }
            _negativeSearchCache.TryRemove(cacheKey, out _);
        }

        if (IsApiBlocked()) return null;

        // Limpiar título y artista usando el motor musical de radio
        var (cleanArtist, cleanTitle) = PrepareSearchTerms(artist, title);
        if (IsNonMusicOrGenericTitle(cleanTitle))
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Skipping non-music/generic title: artist='{artist}', title='{title}'");
            return null;
        }

        try
        {
            // Motor de búsqueda multi-nivel en el catálogo oficial de Spotify (enfoque radio).
            // Para fuentes externas no consultamos /me/player/currently-playing para ahorrar cuota.
            var (spotifyResult, searchAttempted) = await SearchSpotifyTrackAsync(cleanTitle, cleanArtist);
            if (spotifyResult != null && (!string.IsNullOrEmpty(spotifyResult.Id) || !string.IsNullOrEmpty(spotifyResult.ArtworkUrl)))
            {
                SaveToCache(cacheKey, spotifyResult);
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Recognized track via Spotify Search Engine: {spotifyResult.Id} ('{spotifyResult.Title}' - '{spotifyResult.Artist}')");
                return spotifyResult;
            }

            if (searchAttempted && !IsApiBlocked())
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] No Spotify match for '{cleanArtist}' - '{cleanTitle}' (cached miss).");
                SaveNegativeCache(cacheKey);
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ResolveTrackDetails error: {ex.Message}");
        }

        return null;
    }

    private void SaveNegativeCache(string cacheKey)
    {
        if (_negativeSearchCache.Count >= MaxCacheEntries)
        {
            var oldestKey = _negativeSearchCache.Keys.FirstOrDefault();
            if (oldestKey != null)
            {
                _negativeSearchCache.TryRemove(oldestKey, out _);
            }
        }
        _negativeSearchCache[cacheKey] = DateTime.UtcNow.Add(NegativeCacheTtl);
    }

    private void SaveToCache(string cacheKey, SpotifyTrackDetails details)
    {
        if (_trackDetailsCache.Count >= MaxCacheEntries)
        {
            var oldestKey = _trackDetailsCache.Keys.FirstOrDefault();
            if (oldestKey != null)
            {
                _trackDetailsCache.TryRemove(oldestKey, out _);
                _trackIdCache.TryRemove(oldestKey, out _);
            }
        }

        _trackDetailsCache[cacheKey] = details;
        if (!string.IsNullOrEmpty(details.Id))
        {
            _trackIdCache[cacheKey] = details.Id;
        }
    }

    private async Task<(SpotifyTrackDetails? Result, bool SearchAttempted)> SearchSpotifyTrackAsync(string cleanTitle, string? cleanArtist)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle) || IsApiBlocked()) return (null, false);

        var tokenPair = await ResolveSearchAccessTokenAsync();
        if (tokenPair == null)
        {
            FlyoutWindow.LogSpotifyDebug("[SpotifyService] Search aborted: no access token available.");
            return (null, false);
        }

        string primaryArtist = !string.IsNullOrWhiteSpace(cleanArtist) ? ExtractPrimaryArtist(cleanArtist) : "";
        string coreTitle = ExtractCoreTitle(cleanTitle);

        // Nivel 1: Consulta natural que combina artista y título completos
        if (!string.IsNullOrWhiteSpace(cleanArtist))
        {
            string naturalQuery = $"{cleanArtist} {cleanTitle}";
            var res1 = await ExecuteSpotifySearchRequestAsync(
                query: naturalQuery,
                accessToken: tokenPair.Value.Token,
                isUserToken: tokenPair.Value.IsUserToken,
                cleanTitle: cleanTitle,
                cleanArtist: cleanArtist);
            if (res1 != null) return (res1, true);
            if (IsApiBlocked()) return (null, false);
        }

        // Nivel 2: Consulta natural con artista primario y título nuclear (elimina ruido de subtítulos y colaboraciones)
        if (!string.IsNullOrWhiteSpace(primaryArtist) &&
            (primaryArtist != cleanArtist || coreTitle != cleanTitle))
        {
            string coreNaturalQuery = $"{primaryArtist} {coreTitle}";
            var res2 = await ExecuteSpotifySearchRequestAsync(
                query: coreNaturalQuery,
                accessToken: tokenPair.Value.Token,
                isUserToken: tokenPair.Value.IsUserToken,
                cleanTitle: cleanTitle,
                cleanArtist: cleanArtist);
            if (res2 != null) return (res2, true);
            if (IsApiBlocked()) return (null, false);
        }

        // Nivel 3: Búsqueda estructurada por campos con artista primario y título nuclear
        if (!string.IsNullOrWhiteSpace(primaryArtist))
        {
            string safeCoreTitle = coreTitle.Replace("\"", "");
            string safePrimaryArtist = primaryArtist.Replace("\"", "");
            string fieldQuery = $"track:{safeCoreTitle} artist:{safePrimaryArtist}";
            var res3 = await ExecuteSpotifySearchRequestAsync(
                query: fieldQuery,
                accessToken: tokenPair.Value.Token,
                isUserToken: tokenPair.Value.IsUserToken,
                cleanTitle: cleanTitle,
                cleanArtist: cleanArtist);
            if (res3 != null) return (res3, true);
            if (IsApiBlocked()) return (null, false);
        }

        // Nivel 4: Búsqueda solo por título (cuando el artista está ausente o no se encontró con artista)
        {
            string safeTitle = cleanTitle.Replace("\"", "");
            var res4 = await ExecuteSpotifySearchRequestAsync(
                query: safeTitle,
                accessToken: tokenPair.Value.Token,
                isUserToken: tokenPair.Value.IsUserToken,
                cleanTitle: cleanTitle,
                cleanArtist: cleanArtist);
            if (res4 != null) return (res4, true);
        }

        return (null, !IsApiBlocked());
    }

    private async Task<SpotifyTrackDetails?> ExecuteSpotifySearchRequestAsync(
        string query,
        string accessToken,
        bool isUserToken,
        string cleanTitle,
        string? cleanArtist,
        bool isRetryAfterAuthError = false)
    {
        if (IsApiBlocked()) return null;

        try
        {
            string encodedQuery = Uri.EscapeDataString(query);
            string url = $"{BaseApiUrl}/search?q={encodedQuery}&type=track&limit={SpotifySearchLimit}";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Add("User-Agent", "AudioTray/1.0 (Windows Spotify Track Fetcher)");

            var response = await _http.SendAsync(request);

            if ((int)response.StatusCode == 429)
            {
                await HandleRateLimitResponseAsync(response, "search");
                return null;
            }

            // Reintentar automáticamente en 401 o 403 invalidando el token
            if ((response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden) &&
                !isRetryAfterAuthError)
            {
                if (isUserToken)
                {
                    _accessToken = null;
                    _tokenExpiresAtUtc = DateTime.MinValue;
                }
                else
                {
                    InvalidateAppToken();
                }

                var freshToken = await ResolveSearchAccessTokenAsync(
                    forceRefreshAppToken: !isUserToken,
                    skipUserToken: isUserToken);

                if (freshToken != null)
                {
                    return await ExecuteSpotifySearchRequestAsync(
                        query: query,
                        accessToken: freshToken.Value.Token,
                        isUserToken: freshToken.Value.IsUserToken,
                        cleanTitle: cleanTitle,
                        cleanArtist: cleanArtist,
                        isRetryAfterAuthError: true);
                }
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                string errBody = await response.Content.ReadAsStringAsync();
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Search HTTP {(int)response.StatusCode} ({response.StatusCode}) for '{query}': {errBody}");
                return null;
            }

            var bodyString = await response.Content.ReadAsStringAsync();
            using var json = JsonDocument.Parse(bodyString);

            if (json.RootElement.TryGetProperty("tracks", out var tracksObj) &&
                tracksObj.TryGetProperty("items", out var itemsArray) &&
                itemsArray.ValueKind == JsonValueKind.Array &&
                itemsArray.GetArrayLength() > 0)
            {
                var bestCandidate = SelectBestAlbumPrioritizedTrack(itemsArray, cleanTitle, cleanArtist);
                if (bestCandidate.HasValue)
                {
                    return ParseTrackDetails(bestCandidate.Value);
                }
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ExecuteSearch error for '{query}': {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Resuelve el ID de Spotify de la pista dada.
    /// </summary>
    public async Task<string?> ResolveTrackIdAsync(string? artist, string? title, bool isSpotifySource = false)
    {
        var details = await ResolveTrackDetailsAsync(artist, title, isSpotifySource);
        return details?.Id;
    }

    #endregion

    #region Biblioteca de Favoritos (Me/Library)

    public bool? TryGetCachedLikedStatus(string? trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;
        string rawId = trackId.Replace("spotify:track:", "").Trim();
        if (_likedStatusCache.TryGetValue(rawId, out var cached))
        {
            if (DateTime.UtcNow < cached.ExpiresAtUtc)
            {
                return cached.IsLiked;
            }
            _likedStatusCache.TryRemove(rawId, out _);
        }
        return null;
    }

    private void SaveLikedCache(string rawId, bool isLiked)
    {
        if (_likedStatusCache.Count >= MaxCacheEntries)
        {
            var oldestKey = _likedStatusCache.Keys.FirstOrDefault();
            if (oldestKey != null)
            {
                _likedStatusCache.TryRemove(oldestKey, out _);
            }
        }
        _likedStatusCache[rawId] = (isLiked, DateTime.UtcNow.Add(LikedCacheTtl));
    }

    /// <summary>
    /// Consulta a la API si la pista está en los favoritos del usuario (Canciones que te gustan).
    /// Utiliza caché con TTL corto y prioriza /v1/me/tracks/contains sin duplicar llamadas salvo fallback.
    /// </summary>
    public async Task<bool?> CheckIsLikedAsync(string trackId, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;

        string rawId = trackId.Replace("spotify:track:", "").Trim();
        if (!forceRefresh)
        {
            var cached = TryGetCachedLikedStatus(rawId);
            if (cached.HasValue) return cached.Value;
        }

        if (IsApiBlocked()) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            string uri = $"spotify:track:{rawId}";

            // 1. Endpoint oficial de Canciones que te gustan (Saved Tracks / Liked Songs): /v1/me/tracks/contains
            try
            {
                string tracksUrl = $"{BaseApiUrl}/me/tracks/contains?ids={Uri.EscapeDataString(rawId)}";
                using var trkReq = new HttpRequestMessage(HttpMethod.Get, tracksUrl);
                trkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var trkResp = await _http.SendAsync(trkReq);
                if ((int)trkResp.StatusCode == 429)
                {
                    await HandleRateLimitResponseAsync(trkResp, "me/tracks/contains");
                    return null;
                }
                if (trkResp.IsSuccessStatusCode)
                {
                    var json = await trkResp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        bool isLiked = doc.RootElement[0].GetBoolean();
                        SaveLikedCache(rawId, isLiked);
                        FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/tracks/contains result: {isLiked} for {rawId}");
                        return isLiked;
                    }
                }
            }
            catch { }

            if (IsApiBlocked()) return null;

            // 2. Fallback al endpoint unificado de biblioteca /v1/me/library/contains solo si /me/tracks/contains falló
            try
            {
                string libUrl = $"{BaseApiUrl}/me/library/contains?uris={Uri.EscapeDataString(uri)}";
                using var libReq = new HttpRequestMessage(HttpMethod.Get, libUrl);
                libReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var libResp = await _http.SendAsync(libReq);
                if ((int)libResp.StatusCode == 429)
                {
                    await HandleRateLimitResponseAsync(libResp, "me/library/contains");
                    return null;
                }
                if (libResp.IsSuccessStatusCode)
                {
                    var json = await libResp.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                    {
                        bool isLiked = doc.RootElement[0].GetBoolean();
                        SaveLikedCache(rawId, isLiked);
                        FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library/contains result: {isLiked} for {uri}");
                        return isLiked;
                    }
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] CheckIsLiked error: {ex.Message}");
        }

        return null;
    }

    /// <summary>
    /// Agrega o elimina la pista de favoritos en Spotify usando /v1/me/tracks (con fallback a /v1/me/library).
    /// Devuelve el nuevo estado de 'liked' si fue exitoso, o null si falló.
    /// </summary>
    public async Task<bool?> ToggleTrackLikedAsync(string trackId, bool currentLiked)
    {
        if (string.IsNullOrWhiteSpace(trackId) || IsApiBlocked()) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            bool newLikedState = !currentLiked;
            var method = newLikedState ? HttpMethod.Put : HttpMethod.Delete;
            string rawId = trackId.Replace("spotify:track:", "").Trim();
            string uri = $"spotify:track:{rawId}";

            // 1. Sincronizar en Canciones que te gustan (Saved Tracks)
            try
            {
                string legacyUrl = $"{BaseApiUrl}/me/tracks?ids={Uri.EscapeDataString(rawId)}";
                using var legReq = new HttpRequestMessage(method, legacyUrl);
                legReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var legResp = await _http.SendAsync(legReq);
                if ((int)legResp.StatusCode == 429)
                {
                    await HandleRateLimitResponseAsync(legResp, "me/tracks");
                    return null;
                }
                if (legResp.IsSuccessStatusCode)
                {
                    SaveLikedCache(rawId, newLikedState);
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/tracks {method} succeeded -> newLikedState={newLikedState}");
                    return newLikedState;
                }
            }
            catch { }

            if (IsApiBlocked()) return null;

            // 2. Fallback a Biblioteca (/me/library) solo si /me/tracks no respondió con éxito
            try
            {
                string url = $"{BaseApiUrl}/me/library?uris={Uri.EscapeDataString(uri)}";
                using var req = new HttpRequestMessage(method, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var resp = await _http.SendAsync(req);
                if ((int)resp.StatusCode == 429)
                {
                    await HandleRateLimitResponseAsync(resp, "me/library");
                    return null;
                }
                if (resp.IsSuccessStatusCode)
                {
                    SaveLikedCache(rawId, newLikedState);
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library {method} succeeded -> newLikedState={newLikedState}");
                    return newLikedState;
                }
            }
            catch { }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ToggleTrackLiked error: {ex.Message}");
        }

        return null;
    }

    #endregion
}
