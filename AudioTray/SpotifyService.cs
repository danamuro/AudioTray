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
    public int DurationMs { get; set; }
    // True when the ID came from Spotify itself (currently-playing or the
    // user's Liked Songs), not from a radio/external search guess.
    public bool IsExactSpotifyTrack { get; set; }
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

    private const int MaxCacheEntries = 5000;
    // Spotify Web API limita GET /v1/search a un máximo de 10 elementos por llamada
    internal const int SpotifySearchLimit = 10;

    private static readonly TimeSpan DefaultQuotaExceededCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultRateLimitCooldown = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan TemporaryFailureCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan LikedStatusRefreshAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan LikedFalseRefreshAge = TimeSpan.FromHours(1);
    private static readonly TimeSpan LikedIncrementalSyncAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan LikedFullSyncAge = TimeSpan.FromDays(7);
    private const int LikedSyncPageSize = 50;
    private const int LikedFullSyncMaxTracks = 1000;

    private static readonly string PersistentCacheFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "AudioTray",
        "spotify_cache.json");

    private readonly HttpClient _http = new()
    {
        Timeout = TimeSpan.FromSeconds(8)
    };

    internal sealed class CachedTrackEntry
    {
        public string Key { get; set; } = string.Empty;
        public SpotifyTrackDetails Details { get; set; } = new();
        public DateTime LastSeenUtc { get; set; } = DateTime.UtcNow;
        public int HitCount { get; set; }
    }

    internal sealed class CachedNegativeEntry
    {
        public string Key { get; set; } = string.Empty;
        public DateTime ExpiresUtc { get; set; }
    }

    internal sealed class CachedLikedEntry
    {
        public string TrackId { get; set; } = string.Empty;
        public bool IsLiked { get; set; }
        public DateTime CheckedUtc { get; set; } = DateTime.UtcNow;
    }

    internal sealed class PersistentCacheFileData
    {
        public List<CachedTrackEntry> Tracks { get; set; } = new();
        public List<CachedNegativeEntry> Negative { get; set; } = new();
        public List<CachedLikedEntry> Liked { get; set; } = new();
        public List<string> LikedTrackIds { get; set; } = new();
        public DateTime LikedSyncUtc { get; set; } = DateTime.MinValue;
        public bool LikedSyncComplete { get; set; }
        public int LikedTotal { get; set; }
        public DateTime ApiBlockedUntilUtc { get; set; } = DateTime.MinValue;
        public bool IsQuotaExceeded { get; set; }
    }

    private readonly ConcurrentDictionary<string, CachedTrackEntry> _trackDetailsCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _negativeSearchCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CachedLikedEntry> _likedStatusCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _temporaryFailureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _likedFailureCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<SpotifyTrackDetails?>>> _resolveInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<bool?>>> _likedCheckInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _likedTrackIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _likedSyncLock = new(1, 1);
    private DateTime _likedSyncUtc = DateTime.MinValue;
    private bool _likedSyncComplete;
    private int _likedTotal;
    private DateTime _likedSyncRetryAfterUtc = DateTime.MinValue;
    private readonly object _cacheSaveLock = new();
    private readonly object _cacheFileLock = new();
    private System.Threading.Timer? _cacheSaveTimer;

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

    private SpotifyService()
    {
        LoadPersistentCache();
    }

    private void LoadPersistentCache()
    {
        try
        {
            if (!File.Exists(PersistentCacheFile)) return;
            var json = File.ReadAllText(PersistentCacheFile);
            var data = JsonSerializer.Deserialize<PersistentCacheFileData>(json);
            if (data == null) return;

            foreach (var entry in data.Tracks
                         .Where(e => !string.IsNullOrWhiteSpace(e.Key) && e.Details != null && !string.IsNullOrWhiteSpace(e.Details.Id))
                         .OrderByDescending(e => e.LastSeenUtc)
                         .Take(MaxCacheEntries))
            {
                _trackDetailsCache[entry.Key] = entry;
            }

            var now = DateTime.UtcNow;
            foreach (var entry in data.Negative.Where(e => !string.IsNullOrWhiteSpace(e.Key) && e.ExpiresUtc > now))
            {
                _negativeSearchCache[entry.Key] = entry.ExpiresUtc;
            }

            foreach (var entry in data.Liked.Where(e => !string.IsNullOrWhiteSpace(e.TrackId)))
            {
                _likedStatusCache[entry.TrackId] = entry;
            }

            foreach (var trackId in data.LikedTrackIds.Where(id => !string.IsNullOrWhiteSpace(id)))
            {
                _likedTrackIds[trackId] = 0;
            }
            _likedSyncUtc = data.LikedSyncUtc;
            _likedSyncComplete = data.LikedSyncComplete;
            _likedTotal = data.LikedTotal;

            if (data.ApiBlockedUntilUtc > now)
            {
                _apiBlockedUntilUtc = data.ApiBlockedUntilUtc;
                _isQuotaExceededBlock = data.IsQuotaExceeded;
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Persistent cache load error: {ex.Message}");
        }
    }

    private void SchedulePersistentCacheSave()
    {
        lock (_cacheSaveLock)
        {
            _cacheSaveTimer?.Dispose();
            _cacheSaveTimer = new System.Threading.Timer(_ => SavePersistentCache(), null, TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        }
    }

    public void FlushPersistentCache()
    {
        lock (_cacheSaveLock)
        {
            _cacheSaveTimer?.Dispose();
            _cacheSaveTimer = null;
        }
        SavePersistentCache();
    }

    private void SavePersistentCache()
    {
        lock (_cacheFileLock)
        {
        try
        {
            var now = DateTime.UtcNow;
            var data = new PersistentCacheFileData
            {
                Tracks = _trackDetailsCache.Values
                    .OrderByDescending(e => e.LastSeenUtc)
                    .Take(MaxCacheEntries)
                    .ToList(),
                Negative = _negativeSearchCache
                    .Where(kv => kv.Value > now)
                    .Select(kv => new CachedNegativeEntry { Key = kv.Key, ExpiresUtc = kv.Value })
                    .ToList(),
                Liked = _likedStatusCache.Values.ToList(),
                LikedTrackIds = _likedTrackIds.Keys.ToList(),
                LikedSyncUtc = _likedSyncUtc,
                LikedSyncComplete = _likedSyncComplete,
                LikedTotal = _likedTotal,
                ApiBlockedUntilUtc = _apiBlockedUntilUtc > now ? _apiBlockedUntilUtc : DateTime.MinValue,
                IsQuotaExceeded = _apiBlockedUntilUtc > now && _isQuotaExceededBlock
            };

            string? dir = Path.GetDirectoryName(PersistentCacheFile);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = PersistentCacheFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(data));
            File.Move(tmp, PersistentCacheFile, true);
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Persistent cache save error: {ex.Message}");
        }
        }
    }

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

        SchedulePersistentCacheSave();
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
            ClearLikedAccountCache();
            SchedulePersistentCacheSave();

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

    private void ClearLikedAccountCache()
    {
        _likedStatusCache.Clear();
        _likedFailureCache.Clear();
        _likedTrackIds.Clear();
        _likedSyncUtc = DateTime.MinValue;
        _likedSyncComplete = false;
        _likedTotal = 0;
        _likedSyncRetryAfterUtc = DateTime.MinValue;
    }

    public void Disconnect()
    {
        _accessToken = null;
        _tokenExpiresAtUtc = DateTime.MinValue;
        _apiBlockedUntilUtc = DateTime.MinValue;
        _isQuotaExceededBlock = false;
        AppSettings.Current.SpotifyRefreshToken = string.Empty;
        AppSettings.Current.Save();
        // La detección de canciones es universal y se conserva; el estado de
        // "Me gusta" pertenece a la cuenta desconectada y se limpia.
        ClearLikedAccountCache();
        _temporaryFailureCache.Clear();
        SchedulePersistentCacheSave();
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

    public static bool IsGenericArtist(string? artist)
    {
        string a = (artist ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(a) ||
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
            a.Equals("Reproductor", StringComparison.OrdinalIgnoreCase) ||
            a.Equals("Spotify", StringComparison.OrdinalIgnoreCase);
    }

    public static (string CleanArtist, string CleanTitle) PrepareSearchTerms(string? artist, string? title)
    {
        string t = CleanMusicText(title ?? string.Empty);
        string a = (artist ?? string.Empty).Trim();

        bool isGenericArtist = IsGenericArtist(a);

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

        int popularity = itemEl.TryGetProperty("popularity", out var popProp) && popProp.ValueKind == JsonValueKind.Number && popProp.TryGetInt32(out int popValue) ? popValue : 0;
        int durationMs = itemEl.TryGetProperty("duration_ms", out var durationProp) && durationProp.ValueKind == JsonValueKind.Number && durationProp.TryGetInt32(out int durationValue) ? durationValue : 0;

        return new SpotifyTrackDetails
        {
            Id = id,
            Title = title,
            Artist = artist,
            AlbumName = albumName,
            ArtworkUrl = artworkUrl,
            SpotifyUri = trackUri,
            Popularity = popularity,
            DurationMs = durationMs
        };
    }

    #endregion

    #region Reconocimiento y Búsqueda de Canciones en Spotify (3 Niveles)

    private static string BuildCacheKey(string? artist, string? title, double durationSeconds = 0)
    {
        var (cleanArtist, cleanTitle) = PrepareSearchTerms(artist, title);
        string durationPart = durationSeconds >= 30
            ? (Math.Round(durationSeconds / 5.0) * 5).ToString(CultureInfo.InvariantCulture)
            : string.Empty;
        return $"{NormalizeForMatch(cleanArtist)}|{NormalizeForMatch(cleanTitle)}|{durationPart}";
    }

    private SpotifyTrackDetails? TryGetCachedTrack(string cacheKey, bool countHit = true)
    {
        if (!_trackDetailsCache.TryGetValue(cacheKey, out var entry)) return null;
        if (countHit)
        {
            entry.LastSeenUtc = DateTime.UtcNow;
            entry.HitCount++;
            SchedulePersistentCacheSave();
        }
        return entry.Details;
    }

    /// <summary>
    /// Busca la misma canción en el caché aunque haya sido detectada desde
    /// otra fuente. La radio guarda la clave sin duración y Spotify con
    /// duración; sin este cruce, la misma canción gastaría otra petición al
    /// cambiar de fuente. Cuando Spotify informa la duración, solo se
    /// reutiliza si la duración guardada coincide (margen de 5 s), para no
    /// confundir versiones distintas con el mismo artista y título.
    /// </summary>
    private SpotifyTrackDetails? TryGetCachedTrackByIdentity(
        string? artist,
        string? title,
        double durationSeconds = 0,
        bool countHit = true)
    {
        var (cleanArtist, cleanTitle) = PrepareSearchTerms(artist, title);
        if (string.IsNullOrWhiteSpace(cleanArtist) || string.IsNullOrWhiteSpace(cleanTitle)) return null;

        string prefix = $"{NormalizeForMatch(cleanArtist)}|{NormalizeForMatch(cleanTitle)}|";
        string normalizedPrimaryArtist = NormalizeForMatch(ExtractPrimaryArtist(cleanArtist));
        string normalizedTitle = NormalizeForMatch(cleanTitle);
        string normalizedCoreTitle = NormalizeForMatch(ExtractCoreTitle(cleanTitle));
        var candidates = _trackDetailsCache.Values
            .Where(e => e.Details != null && !string.IsNullOrWhiteSpace(e.Details.Id) &&
                        (e.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                         (NormalizeForMatch(ExtractPrimaryArtist(e.Details.Artist)) == normalizedPrimaryArtist &&
                          (NormalizeForMatch(e.Details.Title) == normalizedTitle ||
                           NormalizeForMatch(ExtractCoreTitle(e.Details.Title)) == normalizedCoreTitle))));

        CachedTrackEntry? best;
        if (durationSeconds >= 30)
        {
            double durationMs = durationSeconds * 1000.0;
            best = candidates
                .Where(e => e.Details.DurationMs > 0 && Math.Abs(e.Details.DurationMs - durationMs) <= 5000)
                .OrderByDescending(e => _likedTrackIds.ContainsKey(e.Details.Id))
                .ThenByDescending(e => e.Details.IsExactSpotifyTrack)
                .ThenBy(e => Math.Abs(e.Details.DurationMs - durationMs))
                .ThenByDescending(e => e.LastSeenUtc)
                .FirstOrDefault();
        }
        else
        {
            best = candidates
                .OrderByDescending(e => _likedTrackIds.ContainsKey(e.Details.Id))
                .ThenByDescending(e => e.Details.IsExactSpotifyTrack)
                .ThenByDescending(e => e.LastSeenUtc)
                .FirstOrDefault();
        }

        if (best == null) return null;
        if (countHit)
        {
            best.LastSeenUtc = DateTime.UtcNow;
            best.HitCount++;
            SchedulePersistentCacheSave();
        }
        return best.Details;
    }

    public SpotifyTrackDetails? GetCachedResult(string? artist, string? title, double durationSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        return TryGetCachedTrack(BuildCacheKey(artist, title, durationSeconds))
               ?? TryGetCachedTrackByIdentity(artist, title, durationSeconds);
    }

    public async Task<string?> FetchAlbumArtAsync(string? artist, string? title)
    {
        var details = await ResolveTrackDetailsAsync(artist, title);
        return details?.ArtworkUrl;
    }

    /// <summary>
    /// Consulta /v1/me/player/currently-playing solo si esa pista no está ya
    /// identificada en el caché persistente. La duración evita confundir
    /// versiones con el mismo artista y título.
    /// </summary>
    public async Task<SpotifyTrackDetails?> GetCurrentlyPlayingTrackAsync(
        string? artist = null,
        string? title = null,
        double durationSeconds = 0)
    {
        string? cacheKey = null;
        if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(title))
        {
            cacheKey = BuildCacheKey(artist, title, durationSeconds);
            var cached = TryGetCachedTrack(cacheKey)
                         ?? TryGetCachedTrackByIdentity(artist, title, durationSeconds);
            if (cached != null) return cached;
        }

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
                        playingDetails.IsExactSpotifyTrack = true;
                        cacheKey ??= BuildCacheKey(playingDetails.Artist, playingDetails.Title, durationSeconds);
                        SaveToCache(cacheKey, playingDetails);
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

    public async Task<SpotifyTrackDetails?> ResolveTrackDetailsAsync(
        string? artist,
        string? title,
        bool isSpotifySource = false,
        double durationSeconds = 0)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;

        var (cleanArtist, cleanTitle) = PrepareSearchTerms(artist, title);
        if (string.IsNullOrWhiteSpace(cleanTitle) || IsNonMusicOrGenericTitle(cleanTitle))
        {
            return null;
        }

        // Sin artista no se busca solo por título: hay demasiadas canciones
        // distintas con el mismo nombre. PrepareSearchTerms ya separó el
        // formato "Artista - Canción" cuando venía dentro del título.
        if (!isSpotifySource && IsGenericArtist(cleanArtist))
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Skipping title-only search: title='{cleanTitle}'");
            return null;
        }

        // En fuentes externas la duración de una radio/stream puede variar;
        // no debe impedir reutilizar la misma canción ya detectada.
        string cacheKey = BuildCacheKey(cleanArtist, cleanTitle, isSpotifySource ? durationSeconds : 0);
        var cached = TryGetCachedTrack(cacheKey)
                     ?? TryGetCachedTrackByIdentity(cleanArtist, cleanTitle, isSpotifySource ? durationSeconds : 0);
        if (cached != null) return cached;

        string inFlightKey = $"{(isSpotifySource ? "spotify" : "external")}|{cacheKey}";
        var lazy = _resolveInFlight.GetOrAdd(inFlightKey, _ => new Lazy<Task<SpotifyTrackDetails?>>(
            () => ResolveTrackDetailsCoreAsync(cleanArtist, cleanTitle, cacheKey, isSpotifySource, durationSeconds)));
        try
        {
            return await lazy.Value;
        }
        finally
        {
            _resolveInFlight.TryRemove(new KeyValuePair<string, Lazy<Task<SpotifyTrackDetails?>>>(inFlightKey, lazy));
        }
    }

    private async Task<SpotifyTrackDetails?> ResolveTrackDetailsCoreAsync(
        string cleanArtist,
        string cleanTitle,
        string cacheKey,
        bool isSpotifySource,
        double durationSeconds)
    {
        var cached = TryGetCachedTrack(cacheKey, countHit: false)
                     ?? TryGetCachedTrackByIdentity(cleanArtist, cleanTitle, isSpotifySource ? durationSeconds : 0, countHit: false);
        if (cached != null) return cached;

        if (isSpotifySource)
        {
            if (IsConnected && !IsApiBlocked())
            {
                var curPlaying = await GetCurrentlyPlayingTrackAsync(cleanArtist, cleanTitle, durationSeconds);
                if (curPlaying != null && !string.IsNullOrEmpty(curPlaying.Id))
                {
                    SaveToCache(cacheKey, curPlaying);
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Spotify source exact match via currently-playing: {curPlaying.Id} ('{curPlaying.Title}')");
                    return curPlaying;
                }
            }

            FlyoutWindow.LogSpotifyDebug("[SpotifyService] Spotify source active: skipping global search to avoid track ID mismatch.");
            return null;
        }

        if (_negativeSearchCache.TryGetValue(cacheKey, out var negativeExpiresAt))
        {
            if (DateTime.UtcNow < negativeExpiresAt) return null;
            _negativeSearchCache.TryRemove(cacheKey, out _);
            SchedulePersistentCacheSave();
        }

        if (_temporaryFailureCache.TryGetValue(cacheKey, out var retryAfterUtc))
        {
            if (DateTime.UtcNow < retryAfterUtc) return null;
            _temporaryFailureCache.TryRemove(cacheKey, out _);
        }

        if (IsApiBlocked()) return null;

        try
        {
            var (spotifyResult, searchAttempted) = await SearchSpotifyTrackAsync(cleanTitle, cleanArtist);
            if (spotifyResult != null && !string.IsNullOrEmpty(spotifyResult.Id))
            {
                SaveToCache(cacheKey, spotifyResult);
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Recognized track via Spotify Search Engine: {spotifyResult.Id} ('{spotifyResult.Title}' - '{spotifyResult.Artist}')");
                return spotifyResult;
            }

            if (searchAttempted && !IsApiBlocked())
            {
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] No Spotify match for '{cleanArtist}' - '{cleanTitle}' (cached miss for 7 days).");
                SaveNegativeCache(cacheKey);
            }
            else
            {
                _temporaryFailureCache[cacheKey] = DateTime.UtcNow.Add(TemporaryFailureCooldown);
            }
        }
        catch (Exception ex)
        {
            _temporaryFailureCache[cacheKey] = DateTime.UtcNow.Add(TemporaryFailureCooldown);
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] ResolveTrackDetails error: {ex.Message}");
        }

        return null;
    }

    private void SaveNegativeCache(string cacheKey)
    {
        _negativeSearchCache[cacheKey] = DateTime.UtcNow.Add(NegativeCacheTtl);
        SchedulePersistentCacheSave();
    }

    private void SaveToCache(string cacheKey, SpotifyTrackDetails details, bool scheduleSave = true)
    {
        _negativeSearchCache.TryRemove(cacheKey, out _);
        _temporaryFailureCache.TryRemove(cacheKey, out _);

        if (_trackDetailsCache.TryGetValue(cacheKey, out var existing) &&
            string.Equals(existing.Details.Id, details.Id, StringComparison.OrdinalIgnoreCase) &&
            existing.Details.IsExactSpotifyTrack)
        {
            details.IsExactSpotifyTrack = true;
        }

        if (!_trackDetailsCache.ContainsKey(cacheKey) && _trackDetailsCache.Count >= MaxCacheEntries)
        {
            var oldest = _trackDetailsCache.Values.OrderBy(e => e.LastSeenUtc).FirstOrDefault();
            if (oldest != null) _trackDetailsCache.TryRemove(oldest.Key, out _);
        }

        _trackDetailsCache[cacheKey] = new CachedTrackEntry
        {
            Key = cacheKey,
            Details = details,
            LastSeenUtc = DateTime.UtcNow,
            HitCount = 1
        };
        if (scheduleSave) SchedulePersistentCacheSave();
    }

    private async Task<(SpotifyTrackDetails? Result, bool SearchAttempted)> SearchSpotifyTrackAsync(string cleanTitle, string? cleanArtist)
    {
        if (string.IsNullOrWhiteSpace(cleanTitle) || IsGenericArtist(cleanArtist) || IsApiBlocked())
        {
            return (null, false);
        }

        var tokenPair = await ResolveSearchAccessTokenAsync();
        if (tokenPair == null)
        {
            FlyoutWindow.LogSpotifyDebug("[SpotifyService] Search aborted: no access token available.");
            return (null, false);
        }

        string primaryArtist = ExtractPrimaryArtist(cleanArtist!);
        string coreTitle = ExtractCoreTitle(cleanTitle);

        // Nivel 1: artista y título completos.
        string naturalQuery = $"{cleanArtist} {cleanTitle}";
        var res1 = await ExecuteSpotifySearchRequestAsync(
            query: naturalQuery,
            accessToken: tokenPair.Value.Token,
            isUserToken: tokenPair.Value.IsUserToken,
            cleanTitle: cleanTitle,
            cleanArtist: cleanArtist);
        if (res1 != null) return (res1, true);
        if (IsApiBlocked()) return (null, false);

        // Nivel 2: artista principal y título nuclear.
        if (primaryArtist != cleanArtist || coreTitle != cleanTitle)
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

        // Nivel 3: búsqueda estructurada por campos. No hay nivel solo por título.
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
    public async Task<string?> ResolveTrackIdAsync(
        string? artist,
        string? title,
        bool isSpotifySource = false,
        double durationSeconds = 0)
    {
        var details = await ResolveTrackDetailsAsync(artist, title, isSpotifySource, durationSeconds);
        return details?.Id;
    }

    #endregion

    #region Canciones que te gustan (Me gusta)

    public bool? TryGetCachedLikedStatus(string? trackId)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;
        string rawId = trackId.Replace("spotify:track:", "").Trim();
        if (_likedTrackIds.ContainsKey(rawId)) return true;
        if (_likedStatusCache.TryGetValue(rawId, out var cached)) return cached.IsLiked;
        if (_likedSyncComplete && DateTime.UtcNow - _likedSyncUtc < LikedIncrementalSyncAge) return false;
        return null;
    }

    public bool ShouldRefreshLikedStatus(string? trackId, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return true;
        string rawId = trackId.Replace("spotify:track:", "").Trim();

        // A synced Liked Songs ID is authoritative until the next sync;
        // clicking the heart still verifies the real state before toggling.
        if (_likedTrackIds.ContainsKey(rawId)) return false;
        if (_likedSyncComplete && DateTime.UtcNow - _likedSyncUtc < LikedIncrementalSyncAge) return false;
        if (!_likedStatusCache.TryGetValue(rawId, out var cached)) return true;

        var age = DateTime.UtcNow - cached.CheckedUtc;
        // False negatives are the visible bug: a song liked elsewhere can
        // stay unmarked. Re-check those hourly on a song change. A cached
        // true only refreshes on flyout-open after 24 hours, saving quota.
        return cached.IsLiked
            ? forceRefresh && age >= LikedStatusRefreshAge
            : age >= LikedFalseRefreshAge;
    }

    public bool IsCachedLikedStatusStale(string? trackId)
    {
        return ShouldRefreshLikedStatus(trackId, forceRefresh: true);
    }

    public void RememberLikedStatus(string? trackId, bool isLiked)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return;
        string rawId = trackId.Replace("spotify:track:", "").Trim();
        SaveLikedCache(rawId, isLiked);
    }

    private void SaveLikedCache(string rawId, bool isLiked, bool scheduleSave = true)
    {
        _likedFailureCache.TryRemove(rawId, out _);
        _likedStatusCache[rawId] = new CachedLikedEntry
        {
            TrackId = rawId,
            IsLiked = isLiked,
            CheckedUtc = DateTime.UtcNow
        };
        if (isLiked) _likedTrackIds[rawId] = 0;
        else _likedTrackIds.TryRemove(rawId, out _);
        if (scheduleSave) SchedulePersistentCacheSave();
    }

    private bool IsLikedSyncDue(out bool fullSyncDue)
    {
        fullSyncDue = false;
        if (_likedSyncUtc == DateTime.MinValue)
        {
            fullSyncDue = true;
            return true;
        }

        var age = DateTime.UtcNow - _likedSyncUtc;
        fullSyncDue = age >= LikedFullSyncAge ||
                      (!_likedSyncComplete && _likedTotal > 0 &&
                       _likedTotal <= LikedFullSyncMaxTracks && age >= LikedIncrementalSyncAge);
        return fullSyncDue || age >= LikedIncrementalSyncAge;
    }

    private async Task<(int Total, List<SpotifyTrackDetails> Tracks)?> FetchLikedSongsPageAsync(int offset)
    {
        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        string url = $"{BaseApiUrl}/me/tracks?limit={LikedSyncPageSize}&offset={offset}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await _http.SendAsync(req);
        if ((int)resp.StatusCode == 429)
        {
            await HandleRateLimitResponseAsync(resp, "me/tracks sync");
            return null;
        }
        if (!resp.IsSuccessStatusCode)
        {
            string errorBody = await resp.Content.ReadAsStringAsync();
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Liked Songs sync failed: {resp.StatusCode} offset={offset} {errorBody}");
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        int total = doc.RootElement.TryGetProperty("total", out var totalProp) &&
                    totalProp.ValueKind == JsonValueKind.Number && totalProp.TryGetInt32(out int totalValue)
            ? totalValue
            : 0;

        var tracks = new List<SpotifyTrackDetails>();
        if (doc.RootElement.TryGetProperty("items", out var itemsEl) &&
            itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var itemEl in itemsEl.EnumerateArray())
            {
                if (!itemEl.TryGetProperty("track", out var trackEl) ||
                    trackEl.ValueKind != JsonValueKind.Object) continue;
                var details = ParseTrackDetails(trackEl);
                if (details == null || string.IsNullOrWhiteSpace(details.Id)) continue;
                details.IsExactSpotifyTrack = true;
                tracks.Add(details);
            }
        }

        return (total, tracks);
    }

    private void MergeLikedSongs(IEnumerable<SpotifyTrackDetails> tracks)
    {
        foreach (var details in tracks)
        {
            SaveLikedCache(details.Id, true, scheduleSave: false);
            string cacheKey = BuildCacheKey(
                details.Artist,
                details.Title,
                details.DurationMs > 0 ? details.DurationMs / 1000.0 : 0);
            SaveToCache(cacheKey, details, scheduleSave: false);
        }
    }

    /// <summary>
    /// Sincroniza los IDs de "Canciones que te gustan" para pintar el
    /// corazón sin gastar una petición por canción. Spotify devuelve 50
    /// por página: si hay hasta 1.000 favoritos se hace una sincronización
    /// completa semanal (máximo 20 peticiones) y una incremental diaria de
    /// las páginas recientes. Si hay más de 1.000, no se descarga toda la
    /// lista: solo se refrescan los favoritos recientes y el resto se
    /// resuelve con la comprobación individual del corazón.
    /// </summary>
    public async Task EnsureLikedSongsSyncedAsync()
    {
        if (!IsConnected || IsApiBlocked() || DateTime.UtcNow < _likedSyncRetryAfterUtc) return;
        if (!IsLikedSyncDue(out _)) return;

        await _likedSyncLock.WaitAsync();
        try
        {
            if (!IsConnected || IsApiBlocked() || DateTime.UtcNow < _likedSyncRetryAfterUtc) return;
            if (!IsLikedSyncDue(out bool fullSyncDue)) return;

            bool firstSync = _likedSyncUtc == DateTime.MinValue;
            var firstPage = await FetchLikedSongsPageAsync(0);
            if (firstPage == null)
            {
                _likedSyncRetryAfterUtc = DateTime.UtcNow.Add(TimeSpan.FromHours(1));
                return;
            }

            int total = firstPage.Value.Total;
            int pagesFetched = 1;

            if (fullSyncDue && total <= LikedFullSyncMaxTracks)
            {
                var allTracks = new List<SpotifyTrackDetails>(firstPage.Value.Tracks);
                for (int offset = LikedSyncPageSize; offset < total; offset += LikedSyncPageSize)
                {
                    var page = await FetchLikedSongsPageAsync(offset);
                    if (page == null)
                    {
                        _likedSyncRetryAfterUtc = DateTime.UtcNow.Add(TimeSpan.FromHours(1));
                        return;
                    }
                    pagesFetched++;
                    allTracks.AddRange(page.Value.Tracks);
                }

                var newIds = new HashSet<string>(
                    allTracks.Select(t => t.Id),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var oldId in _likedTrackIds.Keys.Where(id => !newIds.Contains(id)).ToList())
                {
                    SaveLikedCache(oldId, false, scheduleSave: false);
                }
                _likedTrackIds.Clear();
                MergeLikedSongs(allTracks);
                _likedSyncComplete = true;
            }
            else
            {
                // Incremental: Spotify devuelve primero los agregados más
                // recientes. Se sigue paginando solo mientras aparezcan IDs
                // nuevos, con un tope de 5 páginas por día.
                var pageTracks = firstPage.Value.Tracks;
                int offset = 0;
                while (true)
                {
                    int newCount = pageTracks.Count(t => !_likedTrackIds.ContainsKey(t.Id));
                    MergeLikedSongs(pageTracks);

                    offset += LikedSyncPageSize;
                    bool mayHaveMoreNew = !firstSync && newCount > 0 && offset < total && pagesFetched < 5;
                    if (!mayHaveMoreNew)
                    {
                        if (!firstSync && newCount > 0 && offset < total && pagesFetched >= 5)
                        {
                            _likedSyncComplete = false;
                        }
                        break;
                    }

                    var nextPage = await FetchLikedSongsPageAsync(offset);
                    if (nextPage == null)
                    {
                        _likedSyncRetryAfterUtc = DateTime.UtcNow.Add(TimeSpan.FromHours(1));
                        return;
                    }
                    pagesFetched++;
                    pageTracks = nextPage.Value.Tracks;
                }

                if (total <= LikedSyncPageSize) _likedSyncComplete = true;
                else if (firstSync) _likedSyncComplete = false;
            }

            _likedTotal = total;
            _likedSyncUtc = DateTime.UtcNow;
            _likedSyncRetryAfterUtc = DateTime.MinValue;
            SchedulePersistentCacheSave();
            FlyoutWindow.LogSpotifyDebug(
                $"[SpotifyService] Liked Songs sync: total={total}, known={_likedTrackIds.Count}, complete={_likedSyncComplete}, pages={pagesFetched}");
        }
        catch (Exception ex)
        {
            _likedSyncRetryAfterUtc = DateTime.UtcNow.Add(TimeSpan.FromHours(1));
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] Liked Songs sync error: {ex.Message}");
        }
        finally
        {
            _likedSyncLock.Release();
        }
    }

    /// <summary>
    /// Consulta únicamente "Canciones que te gustan" mediante
    /// GET /v1/me/library/contains con una URI spotify:track:. Spotify
    /// retiró /me/tracks/contains en 2026; el endpoint genérico con URI de
    /// pista sigue refiriéndose solo a la canción guardada en "Me gusta",
    /// no a playlists ni álbumes. Sin forceRefresh reutiliza el estado
    /// persistente aunque sea antiguo; el refresco se pide al abrir el
    /// flyout si venció o siempre antes de guardar/quitar con un clic.
    /// </summary>
    public async Task<bool?> CheckIsLikedAsync(string trackId, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(trackId)) return null;
        string rawId = trackId.Replace("spotify:track:", "").Trim();

        if (!forceRefresh)
        {
            var cached = TryGetCachedLikedStatus(rawId);
            if (cached.HasValue) return cached.Value;
            if (_likedFailureCache.TryGetValue(rawId, out var retryAfterUtc) &&
                DateTime.UtcNow < retryAfterUtc)
            {
                return null;
            }
        }

        var lazy = _likedCheckInFlight.GetOrAdd(rawId, _ => new Lazy<Task<bool?>>(
            () => CheckIsLikedCoreAsync(rawId)));
        try
        {
            return await lazy.Value;
        }
        finally
        {
            _likedCheckInFlight.TryRemove(new KeyValuePair<string, Lazy<Task<bool?>>>(rawId, lazy));
        }
    }

    private async Task<bool?> CheckIsLikedCoreAsync(string rawId)
    {
        if (IsApiBlocked()) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            string trackUri = Uri.EscapeDataString($"spotify:track:{rawId}");
            string tracksUrl = $"{BaseApiUrl}/me/library/contains?uris={trackUri}";
            using var req = new HttpRequestMessage(HttpMethod.Get, tracksUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await _http.SendAsync(req);
            if ((int)resp.StatusCode == 429)
            {
                await HandleRateLimitResponseAsync(resp, "me/library/contains");
                return null;
            }
            if (resp.IsSuccessStatusCode)
            {
                var json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0)
                {
                    bool isLiked = doc.RootElement[0].GetBoolean();
                    SaveLikedCache(rawId, isLiked);
                    FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library/contains result: {isLiked} for {rawId}");
                    return isLiked;
                }
            }
            else
            {
                string errorBody = await resp.Content.ReadAsStringAsync();
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library/contains failed: {resp.StatusCode} {errorBody}");
            }
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] CheckIsLiked error: {ex.Message}");
        }

        _likedFailureCache[rawId] = DateTime.UtcNow.Add(TemporaryFailureCooldown);
        return null;
    }

    /// <summary>
    /// Deja la pista en el estado deseado de "Me gusta". Primero consulta el
    /// estado real: si ya estaba como el usuario quiere (por ejemplo, la
    /// marcó desde el celular), no vuelve a guardar ni la quita por error.
    /// Usa PUT/DELETE /v1/me/library solo con una URI spotify:track:, que
    /// es el reemplazo vigente de Spotify para guardar/quitar de
    /// "Canciones que te gustan" tras retirar PUT/DELETE /me/tracks.
    /// </summary>
    public async Task<bool?> SetTrackLikedAsync(string trackId, bool desiredLiked)
    {
        if (string.IsNullOrWhiteSpace(trackId) || IsApiBlocked()) return null;
        string rawId = trackId.Replace("spotify:track:", "").Trim();

        bool? actualLiked = await CheckIsLikedAsync(rawId, forceRefresh: true);
        if (!actualLiked.HasValue) return null;
        if (actualLiked.Value == desiredLiked) return desiredLiked;
        if (IsApiBlocked()) return null;

        string? token = await GetValidAccessTokenAsync();
        if (string.IsNullOrEmpty(token)) return null;

        try
        {
            var method = desiredLiked ? HttpMethod.Put : HttpMethod.Delete;
            string trackUri = Uri.EscapeDataString($"spotify:track:{rawId}");
            string url = $"{BaseApiUrl}/me/library?uris={trackUri}";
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
                SaveLikedCache(rawId, desiredLiked);
                FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library {method} succeeded -> liked={desiredLiked}");
                return desiredLiked;
            }

            string errorBody = await resp.Content.ReadAsStringAsync();
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] /me/library {method} failed: {resp.StatusCode} {errorBody}");
        }
        catch (Exception ex)
        {
            FlyoutWindow.LogSpotifyDebug($"[SpotifyService] SetTrackLiked error: {ex.Message}");
        }

        return null;
    }

    public Task<bool?> ToggleTrackLikedAsync(string trackId, bool currentLiked)
    {
        return SetTrackLikedAsync(trackId, !currentLiked);
    }

    #endregion
}
