using System.Diagnostics;
using PhoneDeck.Core;
using Windows.Media.Miracast;
using Windows.Media.Playback;

namespace PhoneDeck.App.Services;

/// <summary>
/// PhoneDeck's own cast receiver, in place of Windows' Wireless Display app. It listens the whole
/// time the Wireless route is chosen, as the app does while open, so the phone can cast before or
/// after capture starts. Each cast plays in a <see cref="MediaPlayer"/> shown in the viewer window.
/// <para>
/// It only reads Windows' "Projecting to this PC" settings (whether a PIN is needed, and so on) and
/// never changes them. The first cast makes Windows ask to let PhoneDeck through the firewall.
/// </para>
/// </summary>
public sealed class CastService
{
    public static CastService Instance { get; } = new();

    private static readonly TimeSpan EndingWait = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private Action<string> _log = _ => { };
    private MiracastReceiverSession? _session;
    private MediaPlayer? _player;
    private MiracastReceiverConnection? _connection;
    // Set while Stop waits for the phone to confirm that the cast it ended is over.
    private ManualResetEventSlim? _ending;
    // When the phone last dropped the cast by itself (Environment.TickCount64), 0 for not since.
    private long _droppedAt;
    // The latest stop, which may still be catching the phone's retries.
    private Task _stopping = Task.CompletedTask;
    private string? _phone;
    private int _generation;
    private bool _starting;

    private CastService()
    {
        AppSettings.Instance.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(AppSettings.ViewerSound)) return;
            lock (_gate)
            {
                if (_player is { } player) player.IsMuted = !AppSettings.Instance.ViewerSound;
            }
            RequestSound();
        };
    }

    public CastStatus Status { get; private set; } = new(CastState.Off);

    /// <summary>Raised on any thread.</summary>
    public event Action? StatusChanged;

    /// <summary>The cast now playing, for a viewer window that opens after it started.</summary>
    public MediaPlayer? CurrentPlayer
    {
        get { lock (_gate) return _player; }
    }

    /// <summary>Listens if the Wireless route is chosen, and stops otherwise.</summary>
    public void Apply(Action<string> log)
    {
        _log = log;
        // Started off the UI thread on purpose: a session made on the UI thread raises its events
        // there, so the cast's player was created on it, and the viewer window drawing that player
        // and the UI thread then waited on each other until both hung. On the thread pool the
        // session and its player stay on background threads, as they did in testing.
        // Stopping runs in the background too: after ending a cast it keeps listening for the
        // phone's retries for up to half a minute.
        if (AppSettings.Instance.DisplayRoute == DisplayRoute.Cast) _ = Task.Run(StartAsync);
        else _ = StopInBackground(afterDropToo: false);
    }

    private async Task StartAsync()
    {
        // A receiver still catching the phone's retries is closed first: two at once don't mix.
        Task stopping;
        lock (_gate) stopping = _stopping;
        await stopping;
        // Another route may have been chosen meanwhile.
        if (AppSettings.Instance.DisplayRoute != DisplayRoute.Cast) return;

        int generation;
        lock (_gate)
        {
            if (_session is not null || _starting) return;
            _starting = true;
            generation = ++_generation;
        }

        SetStatus(new CastStatus(CastState.Starting));
        try
        {
            var receiver = new MiracastReceiver();
            var status = await receiver.GetStatusAsync();
            if (status.WiFiStatus == MiracastReceiverWiFiStatus.MiracastNotSupported)
            {
                _log("cast: this PC's Wi-Fi can't receive a cast (no Wi-Fi Direct)");
                SetStatus(new CastStatus(CastState.Unsupported));
                return;
            }

            var session = await receiver.CreateSessionAsync(null);
            session.ConnectionCreated += OnConnectionCreated;
            session.MediaSourceCreated += OnMediaSourceCreated;
            session.Disconnected += OnDisconnected;

            var result = await session.StartAsync();
            if (result.Status != MiracastReceiverSessionStartStatus.Success)
            {
                session.Dispose();
                _log($"cast: could not start receiving: {result.Status} {result.ExtendedError?.Message}");
                SetStatus(new CastStatus(CastState.Failed, Problem: result.Status.ToString()));
                return;
            }

            lock (_gate)
            {
                // Stopped (or the route changed) while starting.
                if (generation != _generation)
                {
                    session.Dispose();
                    return;
                }
                _session = session;
            }

            _log("cast: ready for the phone");
            // The app listens too while it is open, and the phone may pick it instead.
            if (Process.GetProcessesByName("Receiver").Length > 0)
                _log("cast: the Wireless Display app is also open; close it so the phone casts to PhoneDeck");
            SetStatus(new CastStatus(CastState.Waiting));
        }
        catch (Exception ex)
        {
            _log($"cast: could not start receiving: {ex.Message}");
            SetStatus(new CastStatus(CastState.Failed, Problem: ex.Message));
        }
        finally
        {
            lock (_gate) _starting = false;
        }
    }

    private void OnConnectionCreated(MiracastReceiverSession sender, MiracastReceiverConnectionCreatedEventArgs args)
    {
        var name = args.Connection.Transmitter.Name;
        lock (_gate)
        {
            _phone = name;
            _connection = args.Connection;
            _droppedAt = 0;
        }
        _log($"cast: {name} connected");
    }

    private void OnMediaSourceCreated(MiracastReceiverSession sender, MiracastReceiverMediaSourceCreatedEventArgs args)
    {
        var player = new MediaPlayer
        {
            RealTimePlayback = true,
            IsMuted = !AppSettings.Instance.ViewerSound,
            Source = args.MediaSource,
        };
        player.MediaOpened += (opened, _) =>
        {
            var session = opened.PlaybackSession;
            _log($"cast: picture {session.NaturalVideoWidth}x{session.NaturalVideoHeight}");
            OnUiThread(() => ViewerService.Instance.SetCastVideoSize((int)session.NaturalVideoWidth, (int)session.NaturalVideoHeight));
            // Only now: asked while the cast was still being set up, the phone's reply was empty.
            RequestSound();
        };
        player.MediaFailed += (_, failed) => _log($"cast: playback failed: {failed.Error} {failed.ErrorMessage}");

        MediaPlayer? old;
        string? phone;
        lock (_gate)
        {
            old = _player;
            _player = player;
            phone = _phone;
        }

        // The old player is closed by the viewer once it has stopped drawing it; closing it here
        // while the window still used it hung the window when the phone left DeX.
        OnUiThread(() => ViewerService.Instance.ShowCast(player, _log, retired: old));
        // The phone waits for the receiver to start playing, and gives up after about half a minute.
        player.Play();
        SetStatus(new CastStatus(CastState.Connected, phone));
    }

    /// <summary>
    /// Asks the phone to stop sending sound while Sound is off: it holds the picture back to match
    /// the sound, and on Linux casting without it was clearly faster (Dec 2026). A phone may ignore
    /// this. Off the caller's thread: it can block.
    /// </summary>
    private void RequestSound()
    {
        MiracastReceiverConnection? connection;
        lock (_gate) connection = _connection;
        if (connection is null) return;
        _ = Task.Run(() =>
        {
            var mute = !AppSettings.Instance.ViewerSound;
            try
            {
                var control = connection.StreamControl;
                if (control.MuteAudio != mute)
                {
                    control.MuteAudio = mute;
                    _log(mute ? "cast: asked the phone to stop sending sound" : "cast: asked the phone to send sound");
                }
            }
            // The cast itself goes on without it.
            catch (Exception ex) { _log($"cast: sound request: {ex.Message}"); }
        });
    }

    private void OnDisconnected(MiracastReceiverSession sender, MiracastReceiverDisconnectedEventArgs args)
    {
        MediaPlayer? old;
        lock (_gate)
        {
            // Not an end PhoneDeck asked for: the phone dropped the cast and may try again.
            if (_ending is null) _droppedAt = Environment.TickCount64;
            _ending?.Set();
            old = _player;
            _player = null;
            _phone = null;
            _connection = null;
        }
        _log("cast: the phone disconnected");
        OnUiThread(() => ViewerService.Instance.ShowCast(null, _log, retired: old));
        lock (_gate)
        {
            if (_session is null) return;
        }
        SetStatus(new CastStatus(CastState.Waiting));
    }

    /// <summary>
    /// The user closed the cast's window: ends the cast on the phone too, instead of leaving it
    /// casting to nothing. The receiver then starts afresh for the next cast, once the phone has
    /// stopped trying again (about 12 s); left running, it would take that retry and reopen the window.
    /// </summary>
    public void EndCast()
    {
        lock (_gate)
        {
            if (_connection is null) return;
        }
        _log("cast: its window was closed; ending the cast");
        _ = StopInBackground(afterDropToo: false);
        if (AppSettings.Instance.DisplayRoute == DisplayRoute.Cast) _ = Task.Run(StartAsync);
    }

    /// <summary>
    /// On exit: stops off the UI thread, since catching the phone's retries can take up to
    /// <see cref="CastRetryWindow.MaxListen"/>.
    /// </summary>
    public Task StopForExitAsync() => StopInBackground(afterDropToo: true);

    /// <summary>
    /// Runs <see cref="Stop"/> on the thread pool and remembers it, so a receiver started again
    /// meanwhile waits until this one has finished catching retries.
    /// </summary>
    private Task StopInBackground(bool afterDropToo)
    {
        Task task;
        lock (_gate)
        {
            var previous = _stopping;
            task = _stopping = Task.Run(async () =>
            {
                await previous;
                Stop(afterDropToo);
            });
        }
        return task;
    }

    /// <summary>Stops listening and ends any cast.</summary>
    /// <param name="afterDropToo">
    /// Also keep listening if there was no cast to end but the phone dropped one shortly before
    /// (on exit): it may still be retrying.
    /// </param>
    private void Stop(bool afterDropToo)
    {
        MiracastReceiverSession? session;
        MediaPlayer? player;
        MiracastReceiverConnection? connection;
        long droppedAt;
        lock (_gate)
        {
            _generation++;
            session = _session;
            _session = null;
            player = _player;
            _player = null;
            connection = _connection;
            _connection = null;
            _phone = null;
            droppedAt = _droppedAt;
            _droppedAt = 0;
        }

        if (session is null && player is null && Status.State == CastState.Off) return;
        if (session is not null)
        {
            session.ConnectionCreated -= OnConnectionCreated;
            session.MediaSourceCreated -= OnMediaSourceCreated;
        }

        // Ends the cast on the phone as its own Disconnect would. Just dropping the session looks
        // to the phone like a lost link, so it cast again at once, and with PhoneDeck gone Windows
        // opened its Wireless Display app to take it.
        var ended = false;
        if (connection is not null)
        {
            using var ending = new ManualResetEventSlim(false);
            lock (_gate) _ending = ending;
            try
            {
                connection.Disconnect(MiracastReceiverDisconnectReason.DisconnectedByUser);
                ended = true;
                _log("cast: ended the cast on the phone");
                // The session stays open a moment so the phone gets the message. On a slow PC (the
                // Surface Go 3) closing straight away left the phone casting again, and Windows
                // opened its Wireless Display app; waiting fixed it (tested 26 Nov 2026). Windows
                // usually raises no Disconnected for an end the receiver asked for, so the full
                // wait is normal. The receiver's events come on its own threads, so waiting here
                // can't hang them.
                _log(ending.Wait(EndingWait)
                    ? "cast: the phone confirmed the end"
                    : $"cast: gave the phone {EndingWait.TotalSeconds:0} s to end the cast");
            }
            catch (Exception ex) { _log($"cast: ending the cast: {ex.Message}"); }
            finally
            {
                lock (_gate) _ending = null;
            }
        }
        if (session is not null) session.Disconnected -= OnDisconnected;

        var guard = session is not null && (ended
            || (afterDropToo && CastRetryWindow.ShouldListen(droppedAt, Environment.TickCount64)));

        player?.Dispose();
        try { session?.Dispose(); }
        catch (Exception ex) { _log($"cast: stopping: {ex.Message}"); }
        if (session is not null) _log("cast: stopped receiving");
        SetStatus(new CastStatus(CastState.Off));

        // The 2 s alone wasn't enough on the Surface Pro (26 Nov 2026): the phone cast again about
        // 4 s after being told to stop, and Windows sent that to its Wireless Display app. So a
        // Wireless Display that starts meanwhile is closed. (A fresh receiver to refuse the retry
        // was tried too, but Windows never let one start this soon: 0 of 7 exits, 27 Nov 2026.)
        if (guard) GuardAgainstRetries(ended ? null : droppedAt);
    }

    /// <summary>
    /// For a while after a cast ends, a Wireless Display app that starts is closed. Ends once
    /// nothing has started for <see cref="CastRetryWindow.Quiet"/> (at most
    /// <see cref="CastRetryWindow.MaxListen"/>). Runs on the thread pool; nothing is shown.
    /// </summary>
    /// <param name="droppedAt">When the phone dropped the cast, if that is why; null after ending one.</param>
    private void GuardAgainstRetries(long? droppedAt)
    {
        _log(droppedAt is { } dropped
            ? $"cast: the phone dropped the cast {(Environment.TickCount64 - dropped) / 1000} s ago; " +
              "watching in case it tries again"
            : "cast: watching in case the phone tries again");

        var startedAt = Environment.TickCount64;
        var watchFrom = DateTime.Now.AddSeconds(-1);
        // Only a Wireless Display that starts from now on is closed, never one already open.
        var alreadyOpen = Process.GetProcessesByName("Receiver").Select(p => p.Id).ToHashSet();
        long lastRetryAt = 0;
        var closed = 0;

        int wait;
        while ((wait = CastRetryWindow.RemainingMs(startedAt, lastRetryAt, Environment.TickCount64)) > 0)
        {
            if (CloseNewWirelessDisplay(alreadyOpen, watchFrom))
            {
                closed++;
                // Counts as the phone trying again, so watching goes on a while longer.
                lastRetryAt = Environment.TickCount64;
            }
            Thread.Sleep(Math.Min(wait, 500));
        }

        _log(closed == 0
            ? "cast: the phone didn't try again"
            : $"cast: done watching (closed Wireless Display {closed} time(s))");
    }

    /// <summary>
    /// Closes a Wireless Display app that started after <paramref name="since"/> and wasn't open
    /// before. Nothing is casting to it: PhoneDeck has just ended the cast.
    /// </summary>
    private bool CloseNewWirelessDisplay(HashSet<int> alreadyOpen, DateTime since)
    {
        var any = false;
        foreach (var process in Process.GetProcessesByName("Receiver"))
        {
            using (process)
            {
                try
                {
                    if (alreadyOpen.Contains(process.Id) || process.StartTime < since) continue;
                    process.Kill();
                    alreadyOpen.Add(process.Id);
                    any = true;
                    _log("cast: Windows opened Wireless Display for the phone's retry; closed it");
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Gone already, or not ours to read.
                }
            }
        }
        return any;
    }

    private void SetStatus(CastStatus status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    /// <summary>Never runs inline: the receiver's threads must not wait on the UI.</summary>
    private static void OnUiThread(Action action) =>
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(action);
}
