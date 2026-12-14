using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace AudioTray;

public class MediaSessionItem
{
    public string Id { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string AppEmoji { get; set; } = "🎵";
    public string Title { get; set; } = "Sin reproducción";
    public string Artist { get; set; } = "Ninguna fuente activa";
    public string AlbumTitle { get; set; } = string.Empty;
    public BitmapImage? Thumbnail { get; set; }
    public bool IsPlaying { get; set; }
    public bool IsSelected { get; set; }
    public TimeSpan Position { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTime TimelineUpdatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastActivityUtc { get; set; } = DateTime.UtcNow;
    public GlobalSystemMediaTransportControlsSession? RawSession { get; set; }
}

public class MediaManager
{
    private GlobalSystemMediaTransportControlsSessionManager? _sessionManager;
    private readonly List<MediaSessionItem> _sessions = new();
    private readonly HashSet<string> _dismissedSessionIds = new();
    private readonly Dictionary<string, (string Title, string Artist, string AlbumTitle, BitmapImage? Thumbnail)> _metadataCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GlobalSystemMediaTransportControlsSession> _subscribedSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _sessionLastActivity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _previousPlayingStates = new(StringComparer.OrdinalIgnoreCase);
    private string? _manualSelectionId;
    private DateTime _manualSelectionTime = DateTime.MinValue;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private CancellationTokenSource? _debounceCts;
    private string? _selectedSessionId;
    private readonly object _lock = new();
    private DateTime _lastHadSessionsTime = DateTime.MinValue;
    private System.Threading.Timer? _pollTimer;
    private string? _lastNotifiedSignature;

    public event Action<IReadOnlyList<MediaSessionItem>, MediaSessionItem?>? SessionsUpdated;

    public async Task InitializeAsync()
    {
        try
        {
            _sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_sessionManager != null)
            {
                _sessionManager.CurrentSessionChanged += SessionManager_CurrentSessionChanged;
                _sessionManager.SessionsChanged += SessionManager_SessionsChanged;
                await RefreshAllSessionsAsync();
            }

            // Timer de latido (heartbeat) cada 1000ms: garantiza que transiciones de pista (autoplay/siguiente canción)
            // se reflejen puntualmente aunque Windows o la app (Spotify/Chrome) no disparen MediaPropertiesChanged.
            if (_pollTimer == null)
            {
                _pollTimer = new System.Threading.Timer(async _ =>
                {
                    await PeriodicCheckAsync();
                }, null, 1000, 1000);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] Init error: {ex.Message}");
        }
    }

    private async Task PeriodicCheckAsync()
    {
        // Si ya hay un refresco en ejecución, no apilar tareas
        if (!await _refreshLock.WaitAsync(0))
        {
            return;
        }

        try
        {
            if (_sessionManager == null)
            {
                _sessionManager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (_sessionManager != null)
                {
                    _sessionManager.CurrentSessionChanged += SessionManager_CurrentSessionChanged;
                    _sessionManager.SessionsChanged += SessionManager_SessionsChanged;
                }
            }

            if (_sessionManager != null)
            {
                await RefreshInternalAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] PeriodicCheck error: {ex.Message}");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void RequestRefresh(int delayMs = 60)
    {
        lock (_lock)
        {
            _debounceCts?.Cancel();
            _debounceCts = new CancellationTokenSource();
            var token = _debounceCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (delayMs > 0)
                    {
                        await Task.Delay(delayMs, token);
                    }
                    if (!token.IsCancellationRequested)
                    {
                        await RefreshAllSessionsAsync();
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MediaManager] Debounce refresh error: {ex.Message}");
                }
            }, token);
        }
    }

    private void SessionManager_SessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        RequestRefresh(80);
    }

    private void SessionManager_CurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        try
        {
            var cur = sender.GetCurrentSession();
            var appId = cur?.SourceAppUserModelId;
            if (!string.IsNullOrEmpty(appId))
            {
                lock (_lock)
                {
                    _sessionLastActivity[appId] = DateTime.UtcNow;
                }
            }
        }
        catch { }

        RequestRefresh(30);
    }

    private void UpdateSessionSubscriptions(IReadOnlyList<GlobalSystemMediaTransportControlsSession> currentSessions)
    {
        lock (_lock)
        {
            var currentAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var session in currentSessions)
            {
                var appId = session.SourceAppUserModelId ?? "Desconocido";
                currentAppIds.Add(appId);

                if (!_subscribedSessions.ContainsKey(appId))
                {
                    try
                    {
                        session.PlaybackInfoChanged += RawSession_PlaybackInfoChanged;
                        session.MediaPropertiesChanged += RawSession_MediaPropertiesChanged;
                        session.TimelinePropertiesChanged += RawSession_TimelinePropertiesChanged;
                        _subscribedSessions[appId] = session;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[MediaManager] Subscribe error for {appId}: {ex.Message}");
                    }
                }
            }

            // Limpiar sesiones que ya no existen para evitar fugas de memoria
            var toRemove = _subscribedSessions.Keys.Where(k => !currentAppIds.Contains(k)).ToList();
            foreach (var appId in toRemove)
            {
                if (_subscribedSessions.TryGetValue(appId, out var oldSession))
                {
                    try
                    {
                        oldSession.PlaybackInfoChanged -= RawSession_PlaybackInfoChanged;
                        oldSession.MediaPropertiesChanged -= RawSession_MediaPropertiesChanged;
                        oldSession.TimelinePropertiesChanged -= RawSession_TimelinePropertiesChanged;
                    }
                    catch { }
                    _subscribedSessions.Remove(appId);
                }
            }
        }
    }

    public async Task RefreshAllSessionsAsync()
    {
        if (_sessionManager == null)
        {
            NotifyUpdated();
            return;
        }

        await _refreshLock.WaitAsync();
        try
        {
            await RefreshInternalAsync();
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task RefreshInternalAsync()
    {
        if (_sessionManager == null) return;

        try
        {
            var rawSessions = _sessionManager.GetSessions();

            // Si temporalmente la lista de sesiones está vacía durante transición de pista:
            if (rawSessions.Count == 0 && (DateTime.UtcNow - _lastHadSessionsTime).TotalSeconds < 3.0)
            {
                await Task.Delay(150);
                rawSessions = _sessionManager.GetSessions();
            }

            if (rawSessions.Count > 0)
            {
                _lastHadSessionsTime = DateTime.UtcNow;
            }

            UpdateSessionSubscriptions(rawSessions);

            var updatedItems = new List<MediaSessionItem>();

            foreach (var raw in rawSessions)
            {
                var appId = raw.SourceAppUserModelId ?? "Desconocido";
                var (displayName, emoji) = FormatAppNameAndEmoji(appId);

                var item = new MediaSessionItem
                {
                    Id = appId,
                    AppId = appId,
                    DisplayName = displayName,
                    AppEmoji = emoji,
                    RawSession = raw
                };

                try
                {
                    var playbackInfo = raw.GetPlaybackInfo();
                    if (playbackInfo != null)
                    {
                        item.IsPlaying = playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    }

                    var timeline = raw.GetTimelineProperties();
                    if (timeline != null)
                    {
                        var start = timeline.StartTime;
                        var end = timeline.EndTime;
                        var pos = timeline.Position;
                        item.Duration = end > start ? end - start : end;
                        item.Position = pos > start ? pos - start : pos;
                        if (item.Position > item.Duration && item.Duration > TimeSpan.Zero)
                        {
                            item.Position = item.Duration;
                        }
                        item.TimelineUpdatedUtc = timeline.LastUpdatedTime != default
                            ? timeline.LastUpdatedTime.UtcDateTime
                            : DateTime.UtcNow;
                    }

                    // Si la fuente vuelve a reproducir activamente, reactivarla
                    if (item.IsPlaying)
                    {
                        lock (_lock)
                        {
                            _dismissedSessionIds.Remove(appId);
                        }
                    }
                    else
                    {
                        bool isDismissed;
                        lock (_lock)
                        {
                            isDismissed = _dismissedSessionIds.Contains(appId);
                        }
                        if (isDismissed)
                        {
                            continue;
                        }
                    }

                    GlobalSystemMediaTransportControlsSessionMediaProperties? mediaProps = null;
                    try
                    {
                        mediaProps = await raw.TryGetMediaPropertiesAsync();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[MediaManager] TryGetMediaPropertiesAsync error: {ex.Message}");
                    }

                    if (mediaProps != null && !string.IsNullOrWhiteSpace(mediaProps.Title))
                    {
                        item.Title = mediaProps.Title;
                        item.Artist = string.IsNullOrWhiteSpace(mediaProps.Artist) ? displayName : mediaProps.Artist;
                        item.AlbumTitle = mediaProps.AlbumTitle ?? string.Empty;

                        // Verificar si coincide con la caché para no redecodificar imagen innecesariamente
                        lock (_lock)
                        {
                            if (_metadataCache.TryGetValue(appId, out var cached)
                                && string.Equals(cached.Title, item.Title, StringComparison.Ordinal)
                                && string.Equals(cached.Artist, item.Artist, StringComparison.Ordinal)
                                && cached.Thumbnail != null)
                            {
                                item.Thumbnail = cached.Thumbnail;
                            }
                        }

                        // Si es una pista nueva o no tenía miniatura, cargarla
                        if (item.Thumbnail == null && mediaProps.Thumbnail != null)
                        {
                            try
                            {
                                using var stream = await mediaProps.Thumbnail.OpenReadAsync();
                                using var dotNetStream = stream.AsStreamForRead();

                                var memoryStream = new MemoryStream();
                                await dotNetStream.CopyToAsync(memoryStream);
                                memoryStream.Position = 0;

                                var bitmap = new BitmapImage();
                                bitmap.BeginInit();
                                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                                bitmap.StreamSource = memoryStream;
                                bitmap.EndInit();
                                bitmap.Freeze();

                                item.Thumbnail = bitmap;
                            }
                            catch (Exception ex)
                            {
                                System.Diagnostics.Debug.WriteLine($"[MediaManager] Thumbnail load error: {ex.Message}");
                            }
                        }

                        // Actualizar caché de metadatos de esta aplicación
                        lock (_lock)
                        {
                            _metadataCache[appId] = (item.Title, item.Artist, item.AlbumTitle, item.Thumbnail);
                        }
                    }
                    else
                    {
                        // Si Windows devuelve propiedades vacías durante el cambio momentáneo de canción:
                        lock (_lock)
                        {
                            if (_metadataCache.TryGetValue(appId, out var cached))
                            {
                                item.Title = cached.Title;
                                item.Artist = cached.Artist;
                                item.AlbumTitle = cached.AlbumTitle;
                                item.Thumbnail = cached.Thumbnail;
                                RequestRefresh(300);
                            }
                            else
                            {
                                var existing = _sessions.FirstOrDefault(s => s.Id == appId);
                                if (existing != null && existing.Title != "Sin reproducción")
                                {
                                    item.Title = existing.Title;
                                    item.Artist = existing.Artist;
                                    item.AlbumTitle = existing.AlbumTitle;
                                    item.Thumbnail = existing.Thumbnail;
                                    RequestRefresh(300);
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[MediaManager] Item read error: {ex.Message}");
                }

                updatedItems.Add(item);
            }

            lock (_lock)
            {
                // Si la nueva lista está vacía pero acabábamos de tener sesiones hace menos de 2.5s, no borrar para evitar parpadeo
                if (updatedItems.Count == 0 && _sessions.Count > 0 && (DateTime.UtcNow - _lastHadSessionsTime).TotalSeconds < 2.5)
                {
                    return;
                }

                // Detectar si alguna sesión comenzó a reproducir activamente ahora mismo
                bool anyNewPlaybackStarted = false;
                string? newlyPlayingAppId = null;
                foreach (var item in updatedItems)
                {
                    bool wasPlaying = _previousPlayingStates.TryGetValue(item.Id, out bool p) && p;
                    if (item.IsPlaying && !wasPlaying)
                    {
                        anyNewPlaybackStarted = true;
                        newlyPlayingAppId = item.Id;
                        _sessionLastActivity[item.Id] = DateTime.UtcNow;
                    }
                    _previousPlayingStates[item.Id] = item.IsPlaying;
                    item.LastActivityUtc = GetLastActivity(item.Id);
                }

                _sessions.Clear();
                _sessions.AddRange(updatedItems);

                string? activeAppId = null;
                try
                {
                    activeAppId = _sessionManager.GetCurrentSession()?.SourceAppUserModelId;
                    if (!string.IsNullOrEmpty(activeAppId))
                    {
                        _sessionLastActivity[activeAppId] = DateTime.UtcNow;
                    }
                }
                catch { }

                // Selección de la fuente de audio más actual:
                // 1. Si sólo hay una fuente: seleccionar esa única fuente siempre.
                if (_sessions.Count == 1)
                {
                    _selectedSessionId = _sessions[0].Id;
                    _manualSelectionId = null;
                }
                else if (_sessions.Count > 1)
                {
                    // Si el usuario seleccionó manualmente una fuente recientemente (últimos 25s),
                    // mantenerla a menos que otra fuente diferente haya comenzado a reproducir sonido.
                    bool hasRecentManualSelection = _manualSelectionId != null
                        && (DateTime.UtcNow - _manualSelectionTime).TotalSeconds < 25
                        && _sessions.Any(s => s.Id == _manualSelectionId);

                    if (anyNewPlaybackStarted && newlyPlayingAppId != null && newlyPlayingAppId != _manualSelectionId)
                    {
                        _manualSelectionId = null;
                        hasRecentManualSelection = false;
                    }

                    if (hasRecentManualSelection)
                    {
                        _selectedSessionId = _manualSelectionId;
                    }
                    else
                    {
                        // Selección automática de la fuente más actual:
                        // Prioridades:
                        // 1. Sesiones activamente reproduciendo (IsPlaying = true)
                        // 2. Sesión activa reportada por Windows (GetCurrentSession)
                        // 3. Sesiones con información real (Title != "Sin reproducción")
                        // 4. Actividad más reciente en el tiempo (LastActivity)
                        var ordered = _sessions
                            .OrderByDescending(s => s.IsPlaying)
                            .ThenByDescending(s => !string.IsNullOrEmpty(activeAppId) && s.Id == activeAppId)
                            .ThenByDescending(s => s.Title != "Sin reproducción" && !string.IsNullOrWhiteSpace(s.Title))
                            .ThenByDescending(s => GetLastActivity(s.Id))
                            .ToList();

                        _selectedSessionId = ordered.FirstOrDefault()?.Id;
                    }
                }
                else
                {
                    _selectedSessionId = null;
                    _manualSelectionId = null;
                }

                foreach (var s in _sessions)
                {
                    s.IsSelected = (s.Id == _selectedSessionId);
                }
            }

            NotifyUpdated();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] RefreshInternal error: {ex.Message}");
        }
    }

    private DateTime GetLastActivity(string id)
    {
        if (_sessionLastActivity.TryGetValue(id, out var dt))
        {
            return dt;
        }
        return DateTime.MinValue;
    }

    private void RawSession_PlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        try
        {
            var appId = sender.SourceAppUserModelId;
            if (!string.IsNullOrEmpty(appId))
            {
                lock (_lock)
                {
                    _sessionLastActivity[appId] = DateTime.UtcNow;
                }
            }
        }
        catch { }

        RequestRefresh(30);
    }

    private void RawSession_MediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        try
        {
            var appId = sender.SourceAppUserModelId;
            if (!string.IsNullOrEmpty(appId))
            {
                lock (_lock)
                {
                    _sessionLastActivity[appId] = DateTime.UtcNow;
                }
            }
        }
        catch { }

        RequestRefresh(30);
    }

    private void RawSession_TimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        try
        {
            var appId = sender.SourceAppUserModelId;
            if (!string.IsNullOrEmpty(appId))
            {
                lock (_lock)
                {
                    if (sender.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    {
                        _sessionLastActivity[appId] = DateTime.UtcNow;
                    }
                }
            }
        }
        catch { }

        RequestRefresh(30);
    }

    public void SelectSession(string sessionId)
    {
        lock (_lock)
        {
            _selectedSessionId = sessionId;
            _manualSelectionId = sessionId;
            _manualSelectionTime = DateTime.UtcNow;
            _sessionLastActivity[sessionId] = DateTime.UtcNow;

            foreach (var s in _sessions)
            {
                s.IsSelected = (s.Id == _selectedSessionId);
            }
        }
        NotifyUpdated(force: true);
    }

    public void SelectNextSession()
    {
        lock (_lock)
        {
            if (_sessions.Count <= 1) return;
            int currentIndex = _sessions.FindIndex(s => s.Id == _selectedSessionId);
            if (currentIndex < 0) currentIndex = 0;
            int nextIndex = (currentIndex + 1) % _sessions.Count;
            _selectedSessionId = _sessions[nextIndex].Id;
            _manualSelectionId = _selectedSessionId;
            _manualSelectionTime = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(_selectedSessionId))
            {
                _sessionLastActivity[_selectedSessionId] = DateTime.UtcNow;
            }

            foreach (var s in _sessions)
            {
                s.IsSelected = (s.Id == _selectedSessionId);
            }
        }
        NotifyUpdated(force: true);
    }

    public void SelectPreviousSession()
    {
        lock (_lock)
        {
            if (_sessions.Count <= 1) return;
            int currentIndex = _sessions.FindIndex(s => s.Id == _selectedSessionId);
            if (currentIndex < 0) currentIndex = 0;
            int prevIndex = (currentIndex - 1 + _sessions.Count) % _sessions.Count;
            _selectedSessionId = _sessions[prevIndex].Id;
            _manualSelectionId = _selectedSessionId;
            _manualSelectionTime = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(_selectedSessionId))
            {
                _sessionLastActivity[_selectedSessionId] = DateTime.UtcNow;
            }

            foreach (var s in _sessions)
            {
                s.IsSelected = (s.Id == _selectedSessionId);
            }
        }
        NotifyUpdated(force: true);
    }

    public MediaSessionItem? GetCurrentSelectedSession()
    {
        lock (_lock)
        {
            return _sessions.FirstOrDefault(s => s.Id == _selectedSessionId) 
                   ?? _sessions.FirstOrDefault(s => s.IsPlaying)
                   ?? _sessions.FirstOrDefault();
        }
    }

    public IReadOnlyList<MediaSessionItem> GetSessions()
    {
        lock (_lock)
        {
            return _sessions.ToList();
        }
    }

    private void NotifyUpdated(bool force = false)
    {
        IReadOnlyList<MediaSessionItem> list;
        MediaSessionItem? selected;
        lock (_lock)
        {
            list = _sessions.ToList();
            selected = list.FirstOrDefault(s => s.IsSelected) ?? list.FirstOrDefault();
        }

        // Firma de comparación integral para detectar cambios en cualquier sesión
        var sb = new System.Text.StringBuilder();
        sb.Append(list.Count).Append('|')
          .Append(selected?.Id).Append('|')
          .Append(selected?.Title).Append('|')
          .Append(selected?.Artist).Append('|')
          .Append(selected?.IsPlaying).Append('|')
          .Append(selected?.Thumbnail != null).Append('|')
          .Append(selected?.Duration.Ticks ?? 0).Append('|')
          .Append(selected?.Position.Ticks ?? 0).Append('|')
          .Append(selected?.TimelineUpdatedUtc.Ticks ?? 0);
        sb.Append("||");
        foreach (var s in list)
        {
            sb.Append(s.Id).Append(':').Append(s.IsPlaying).Append(':').Append(s.Title).Append(';');
        }
        string signature = sb.ToString();

        if (!force && string.Equals(signature, _lastNotifiedSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastNotifiedSignature = signature;

        var appDispatcher = System.Windows.Application.Current?.Dispatcher;
        if (appDispatcher != null && !appDispatcher.CheckAccess())
        {
            appDispatcher.BeginInvoke(() =>
            {
                SessionsUpdated?.Invoke(list, selected);
            });
        }
        else
        {
            SessionsUpdated?.Invoke(list, selected);
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try
        {
            var selected = GetCurrentSelectedSession();
            var raw = selected?.RawSession ?? _sessionManager?.GetCurrentSession();
            if (raw != null)
            {
                var appId = selected?.Id ?? raw.SourceAppUserModelId;
                if (!string.IsNullOrEmpty(appId))
                {
                    lock (_lock)
                    {
                        _sessionLastActivity[appId] = DateTime.UtcNow;
                    }
                }
                await raw.TryTogglePlayPauseAsync();
                await Task.Delay(80);
                await RefreshAllSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] Toggle error: {ex.Message}");
        }
    }

    public async Task SeekAsync(TimeSpan position)
    {
        try
        {
            var clampedPos = position < TimeSpan.Zero ? TimeSpan.Zero : position;
            var selected = GetCurrentSelectedSession();
            if (selected != null)
            {
                if (selected.Duration > TimeSpan.Zero && clampedPos > selected.Duration)
                {
                    clampedPos = selected.Duration;
                }
                lock (_lock)
                {
                    selected.Position = clampedPos;
                    selected.TimelineUpdatedUtc = DateTime.UtcNow;
                }
                NotifyUpdated(force: true);
            }

            var raw = selected?.RawSession ?? _sessionManager?.GetCurrentSession();
            if (raw != null)
            {
                var timeline = raw.GetTimelineProperties();
                var startOffset = timeline?.StartTime ?? TimeSpan.Zero;
                var target = startOffset + clampedPos;
                await raw.TryChangePlaybackPositionAsync(target.Ticks);
                await Task.Delay(250);
                await RefreshAllSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] Seek error: {ex.Message}");
        }
    }

    public async Task StopCurrentSessionAsync()
    {
        try
        {
            var selected = GetCurrentSelectedSession();
            if (selected != null)
            {
                var targetId = selected.Id;

                // 1. Marcar como descartada para no volver a mostrarla mientras esté inactiva
                lock (_lock)
                {
                    _dismissedSessionIds.Add(targetId);
                }

                // 2. Detener o pausar la sesión en la app
                var raw = selected.RawSession ?? _sessionManager?.GetCurrentSession();
                if (raw != null)
                {
                    try
                    {
                        await raw.TryStopAsync();
                    }
                    catch
                    {
                        try
                        {
                            await raw.TryPauseAsync();
                        }
                        catch { }
                    }
                }

                // 3. Seleccionar la siguiente fuente activa que no esté descartada
                lock (_lock)
                {
                    var remaining = _sessions.Where(s => s.Id != targetId && !_dismissedSessionIds.Contains(s.Id)).ToList();
                    var next = remaining.FirstOrDefault(s => s.IsPlaying) ?? remaining.FirstOrDefault();
                    _selectedSessionId = next?.Id;
                }

                await Task.Delay(120);
                await RefreshAllSessionsAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] Stop error: {ex.Message}");
        }
    }

    public void DismissSession(string sessionId)
    {
        lock (_lock)
        {
            _dismissedSessionIds.Add(sessionId);
            if (_selectedSessionId == sessionId)
            {
                var remaining = _sessions.Where(s => s.Id != sessionId && !_dismissedSessionIds.Contains(s.Id)).ToList();
                var next = remaining.FirstOrDefault(s => s.IsPlaying) ?? remaining.FirstOrDefault();
                _selectedSessionId = next?.Id;
            }
        }
        _ = RefreshAllSessionsAsync();
    }

    public async Task SkipNextAsync()
    {
        try
        {
            var selected = GetCurrentSelectedSession();
            var raw = selected?.RawSession ?? _sessionManager?.GetCurrentSession();
            if (raw != null)
            {
                var appId = selected?.Id ?? raw.SourceAppUserModelId;
                if (!string.IsNullOrEmpty(appId))
                {
                    lock (_lock)
                    {
                        _sessionLastActivity[appId] = DateTime.UtcNow;
                    }
                }
                string? prevTitle = selected?.Title;
                await raw.TrySkipNextAsync();
                
                // Polling activo para detectar el cambio de pista rápidamente (hasta ~2.5s)
                for (int i = 0; i < 9; i++)
                {
                    await Task.Delay(250);
                    await RefreshAllSessionsAsync();
                    
                    var cur = GetCurrentSelectedSession();
                    if (cur != null && !string.IsNullOrWhiteSpace(cur.Title) && cur.Title != "Sin reproducción" && (prevTitle == null || !string.Equals(cur.Title, prevTitle, StringComparison.Ordinal)))
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] SkipNext error: {ex.Message}");
        }
    }

    public async Task SkipPreviousAsync()
    {
        try
        {
            var selected = GetCurrentSelectedSession();
            var raw = selected?.RawSession ?? _sessionManager?.GetCurrentSession();
            if (raw != null)
            {
                var appId = selected?.Id ?? raw.SourceAppUserModelId;
                if (!string.IsNullOrEmpty(appId))
                {
                    lock (_lock)
                    {
                        _sessionLastActivity[appId] = DateTime.UtcNow;
                    }
                }
                string? prevTitle = selected?.Title;
                await raw.TrySkipPreviousAsync();
                
                for (int i = 0; i < 9; i++)
                {
                    await Task.Delay(250);
                    await RefreshAllSessionsAsync();
                    
                    var cur = GetCurrentSelectedSession();
                    if (cur != null && !string.IsNullOrWhiteSpace(cur.Title) && cur.Title != "Sin reproducción" && (prevTitle == null || !string.Equals(cur.Title, prevTitle, StringComparison.Ordinal)))
                    {
                        break;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MediaManager] SkipPrevious error: {ex.Message}");
        }
    }

    private static readonly Dictionary<string, (string DisplayName, string Emoji)> _appDisplayCache = new(StringComparer.OrdinalIgnoreCase);

    public static (string DisplayName, string Emoji) FormatAppNameAndEmoji(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return ("Reproductor", "🎵");

        lock (_appDisplayCache)
        {
            if (_appDisplayCache.TryGetValue(appId, out var cached))
            {
                return cached;
            }
        }

        var result = ResolveAppNameAndEmoji(appId);

        lock (_appDisplayCache)
        {
            _appDisplayCache[appId] = result;
        }

        return result;
    }

    private static (string DisplayName, string Emoji) ResolveAppNameAndEmoji(string appId)
    {
        var lower = appId.ToLowerInvariant();

        // 1. Mapeos prioritarios y rápidos para aplicaciones populares
        if (lower.Contains("spotify")) return ("Spotify", "🟢");
        if (lower.Contains("traydio") || lower.Contains("trdo")) return ("Traydio", "📻");
        if (lower.Contains("chrome")) return ("Chrome", "🌐");
        if (lower.Contains("msedge") || lower.Contains("edge")) return ("Edge", "🌐");
        if (lower.Contains("firefox")) return ("Firefox", "🦊");
        if (lower.Contains("brave")) return ("Brave", "🦁");
        if (lower.Contains("opera")) return ("Opera", "🔴");
        if (lower.Contains("vivaldi")) return ("Vivaldi", "🌐");
        if (lower.Contains("vlc")) return ("VLC", "🟧");
        if (lower.Contains("applemusic") || lower.Contains("apple music") || lower.Contains("itunes")) return ("Apple Music", "🍎");
        if (lower.Contains("tidal")) return ("Tidal", "🌊");
        if (lower.Contains("deezer")) return ("Deezer", "🟣");
        if (lower.Contains("aimp")) return ("AIMP", "🟠");
        if (lower.Contains("foobar")) return ("Foobar2000", "📻");
        if (lower.Contains("youtube") || lower.Contains("ytmusic")) return ("YouTube Music", "▶️");
        if (lower.Contains("soundcloud")) return ("SoundCloud", "☁️");
        if (lower.Contains("zune") || lower.Contains("music.ui") || lower.Contains("wmplayer")) return ("Media Player", "🎵");
        if (lower.Contains("discord")) return ("Discord", "💬");
        if (lower.Contains("telegram")) return ("Telegram", "✈️");
        if (lower.Contains("whatsapp")) return ("WhatsApp", "💬");
        if (lower.Contains("radio")) return ("Radio", "📻");

        // 2. Intentar resolver el nombre real desde el registro de aplicaciones de Windows (AppInfo de UWP / MSIX / Store)
        try
        {
            var appInfo = Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(appId);
            if (appInfo != null)
            {
                var displayName = appInfo.DisplayInfo?.DisplayName;
                if (!string.IsNullOrWhiteSpace(displayName))
                {
                    displayName = displayName.Trim();
                    if (displayName.Equals("Trdo", StringComparison.OrdinalIgnoreCase))
                    {
                        displayName = "Traydio";
                    }
                    return (displayName, ResolveEmojiForName(displayName));
                }
            }
        }
        catch
        {
            // Fallback silencioso si no es una app empaquetada o no se encuentra en el registro
        }

        // 3. Limpieza heurística avanzada para ejecutables o identificadores de paquetes
        var clean = appId;

        // Quitar sufijo de punto de entrada UWP (ej: "!App" o "!Spotify")
        var bangIdx = clean.IndexOf('!');
        if (bangIdx >= 0)
        {
            clean = clean[..bangIdx];
        }

        // Quitar extensión .exe
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean[..^4];
        }

        // Quitar rutas de directorios si vienen incluidas (ej: C:\...\app.exe)
        var lastSlash = clean.LastIndexOfAny(new[] { '\\', '/' });
        if (lastSlash >= 0 && lastSlash < clean.Length - 1)
        {
            clean = clean[(lastSlash + 1)..];
        }

        // Quitar el hash/PublisherId de paquete Store/MSIX (ej: "_kdbpvth5scec4" o "_8wekyb3d8bbwe")
        var lastUnderscore = clean.LastIndexOf('_');
        if (lastUnderscore > 0)
        {
            var suffix = clean[(lastUnderscore + 1)..];
            if (suffix.Length >= 8 && suffix.All(char.IsLetterOrDigit))
            {
                clean = clean[..lastUnderscore];
            }
        }

        // Quitar prefijo de compañía o namespace (ej: "40087JoeFinApps.Trdo" -> "Trdo")
        var lastDot = clean.LastIndexOf('.');
        if (lastDot >= 0 && lastDot < clean.Length - 1)
        {
            clean = clean[(lastDot + 1)..];
        }

        // Mapeo particular tras limpiar
        if (clean.Equals("Trdo", StringComparison.OrdinalIgnoreCase))
        {
            clean = "Traydio";
        }

        if (string.IsNullOrWhiteSpace(clean))
        {
            clean = "Reproductor";
        }
        else if (clean.Length > 1)
        {
            clean = char.ToUpperInvariant(clean[0]) + clean[1..];
        }

        return (clean, ResolveEmojiForName(clean));
    }

    private static string ResolveEmojiForName(string name)
    {
        var lower = name.ToLowerInvariant();
        if (lower.Contains("spotify")) return "🟢";
        if (lower.Contains("traydio") || lower.Contains("radio")) return "📻";
        if (lower.Contains("chrome") || lower.Contains("edge") || lower.Contains("browser")) return "🌐";
        if (lower.Contains("firefox")) return "🦊";
        if (lower.Contains("apple")) return "🍎";
        if (lower.Contains("tidal")) return "🌊";
        if (lower.Contains("deezer")) return "🟣";
        if (lower.Contains("vlc")) return "🟧";
        if (lower.Contains("discord") || lower.Contains("telegram") || lower.Contains("whatsapp")) return "💬";
        return "🎵";
    }
}
