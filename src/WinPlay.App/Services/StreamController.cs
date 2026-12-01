// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net.Sockets;
using WinPlay.Capture;
using WinPlay.Core.Audio;
using WinPlay.Core.Discovery;
using WinPlay.Core.Hap;
using WinPlay.Core.Mirror;
using WinPlay.Core.Raop;

namespace WinPlay.App.Services;

/// <summary>
/// Owns the active streaming sessions — one coordinated <see cref="GroupSession"/> per
/// audio destination and one <see cref="MirrorSession"/> per mirroring destination.
///
/// Each destination is a self-contained lifecycle guarded by its own cancellation token:
/// starting connects and streams; a dropped connection reconnects with backoff; and
/// <see cref="StopAudioAsync"/> cancels that token so a stop is <em>authoritative</em> —
/// no in-flight reconnect can bring a torn-down destination back to life.
/// </summary>
public sealed class StreamController : IAsyncDisposable
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan PinEntryTimeout = TimeSpan.FromSeconds(120);

    private readonly ConcurrentDictionary<string, AudioDestination> _audio = new();
    private readonly ConcurrentDictionary<string, MirrorDestination> _mirrors = new();
    private readonly CredentialStore _credentials = new();
    private readonly SystemAudioMover _mover = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DiagnosticsLog _diagnostics = new();

    public event Action<string, string>? SessionStage;   // key, message
    public event Action<string, Exception>? SessionFailed;
    /// <summary>Hardware volume key while the Windows endpoint is locked for streaming.</summary>
    public event Action<VolumeGesture>? VolumeGesture;

    /// <summary>Rolling in-memory diagnostics log of recent session events (for a status view).</summary>
    public DiagnosticsLog Diagnostics => _diagnostics;

    public StreamController()
    {
        SessionStage += (key, msg) => _diagnostics.Add(key, msg);
        SessionFailed += (key, ex) => _diagnostics.Add(key, $"failed: {ex.Message}");
        _mover.VolumeGestureDetected += gesture => VolumeGesture?.Invoke(gesture);
    }

    /// <summary>
    /// Prompts the user for the PIN a receiver is displaying (argument: receiver name).
    /// Return null to cancel. When unset, PIN-protected receivers simply fail.
    /// </summary>
    public Func<string, Task<string?>>? PinPrompt { get; set; }

    public bool IsAudioActive(string key) => _audio.ContainsKey(key);
    public bool IsMirroring(string key) => _mirrors.ContainsKey(key);
    public int ActiveCount => _audio.Count + _mirrors.Count;

    // ------------------------------------------------------------ audio

    private sealed class AudioDestination(PickerEntry entry, double volumeDb, CancellationTokenSource cts)
    {
        public PickerEntry Entry { get; } = entry;
        public double VolumeDb { get; set; } = volumeDb;
        public CancellationTokenSource Cts { get; } = cts;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public GroupSession? Session { get; set; }
        public volatile bool Stopped;
    }

    public async Task StartAudioAsync(PickerEntry entry, double volumeDb, CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, ct);
        var dest = new AudioDestination(entry, volumeDb, cts);
        await dest.Gate.WaitAsync().ConfigureAwait(false);
        if (!_audio.TryAdd(entry.Key, dest))
        {
            dest.Gate.Release();
            cts.Dispose();
            return; // already active
        }

        try
        {
            try { await StartAudioSessionAsync(dest, retryStartup: true).ConfigureAwait(false); }
            finally { dest.Gate.Release(); }
        }
        catch (Exception ex)
        {
            SessionFailed?.Invoke(entry.Key, ex);
            await StopAudioAsync(entry.Key, dest).ConfigureAwait(false);
            throw;
        }
    }

    // Caller owns the destination gate. Publish only a session whose audio pumps have started.
    private async Task StartAudioSessionAsync(AudioDestination dest, bool retryStartup = false)
    {
        CancellationToken ct = dest.Cts.Token;
        while (true)
        {
            var entry = dest.Entry;
            var session = await ConnectAudioAsync(entry, ResolveMembers(entry), ct).ConfigureAwait(false);
            session.Faulted += error => OnAudioFaulted(dest, session, error);
            try
            {
                ct.ThrowIfCancellationRequested();
                var capture = _mover.CreateCaptureSource(ct);
                await session.StartStreamingAsync(capture, dest.VolumeDb, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                dest.Session = session;
                return;
            }
            catch (Exception ex)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                if (!retryStartup || ex is OperationCanceledException || ct.IsCancellationRequested) throw;
                retryStartup = false;
                SessionStage?.Invoke(entry.Key, $"audio startup failed — retrying: {ex.GetBaseException().Message}");
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<GroupSession> ConnectAudioAsync(PickerEntry entry,
        IReadOnlyList<GroupSession.Member> members, CancellationToken ct)
    {
        try
        {
            return await ConnectAsync(entry, members, ct).ConfigureAwait(false);
        }
        catch (AggregateException ex) when (
            PinPrompt is not null && ex.InnerExceptions.OfType<PairingRequiredException>().Any())
        {
            await PairLeaderAsync(entry, ct).ConfigureAwait(false);
            return await ConnectAsync(entry, ResolveMembers(entry), ct).ConfigureAwait(false);
        }
    }

    /// <summary>Handles a dropped connection: reconnect with backoff unless the destination was stopped.</summary>
    private void OnAudioFaulted(AudioDestination dest, GroupSession failed, Exception error)
    {
        if (dest.Stopped || dest.Cts.IsCancellationRequested) return;
        _ = Task.Run(async () =>
        {
            await dest.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (dest.Stopped || dest.Cts.IsCancellationRequested || !ReferenceEquals(dest.Session, failed)) return;
                dest.Session = null;
                SessionStage?.Invoke(dest.Entry.Key, $"audio stream stopped: {error.Message}");
                await failed.DisposeAsync().ConfigureAwait(false);

                TimeSpan delay = TimeSpan.FromSeconds(2);
                while (!dest.Stopped && !dest.Cts.IsCancellationRequested)
                {
                    SessionStage?.Invoke(dest.Entry.Key, $"connection lost — reconnecting in {delay.TotalSeconds:F0}s");
                    try { await Task.Delay(delay, dest.Cts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }

                    try
                    {
                        await StartAudioSessionAsync(dest).ConfigureAwait(false);
                        SessionStage?.Invoke(dest.Entry.Key, "reconnected");
                        return;
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        SessionStage?.Invoke(dest.Entry.Key, $"reconnect failed: {ex.Message}");
                        delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
                    }
                }
            }
            finally { dest.Gate.Release(); }
        });
    }

    public Task StopAudioAsync(string key) =>
        _audio.TryGetValue(key, out var dest) ? StopAudioAsync(key, dest) : Task.CompletedTask;

    private async Task StopAudioAsync(string key, AudioDestination dest)
    {
        if (!_audio.TryRemove(new KeyValuePair<string, AudioDestination>(key, dest))) return;
        dest.Stopped = true;
        dest.Cts.Cancel();                                  // kills any in-flight reconnect
        await dest.Gate.WaitAsync().ConfigureAwait(false);  // wait out a reconnect mid-flight
        try
        {
            if (dest.Session is { } s) { dest.Session = null; await s.DisposeAsync().ConfigureAwait(false); }
        }
        finally
        {
            dest.Gate.Release();
            dest.Cts.Dispose();
        }
        // Restore local speakers once nothing (audio or mirror) is streaming.
        if (_audio.IsEmpty && _mirrors.IsEmpty) _mover.ExitStreaming();
    }

    public async Task SetVolumeAsync(string key, double volumeDb)
    {
        if (_audio.TryGetValue(key, out var dest))
        {
            dest.VolumeDb = volumeDb;
            if (dest.Session is { } s)
            {
                try { await s.SetVolumeAsync(volumeDb).ConfigureAwait(false); }
                catch (Exception ex) { SessionFailed?.Invoke(key, ex); }
            }
        }
    }

    /// <summary>Pushes now-playing metadata + optional artwork to every active audio destination.</summary>
    public async Task PushNowPlayingAsync(string? title, string? artist, string? album, byte[]? artwork)
    {
        foreach (var dest in _audio.Values)
        {
            if (dest.Session is not { } s) continue;
            try
            {
                await s.SendMetadataAsync(title, artist, album).ConfigureAwait(false);
                if (artwork is { Length: > 0 })
                    await s.SendArtworkAsync(artwork).ConfigureAwait(false);
            }
            catch (Exception) { /* metadata is best-effort */ }
        }
    }

    // ------------------------------------------------------------ screen mirroring

    private sealed record MirrorDestination(MirrorSession Session, ScreenMirrorSource Source);

    /// <summary>Starts mirroring the desktop to an Apple TV (pairs first if needed).</summary>
    public async Task StartMirrorAsync(PickerEntry entry, CancellationToken ct)
    {
        if (_mirrors.ContainsKey(entry.Key)) return;
        var leader = entry.Leader;
        if (leader.Subtype is not AirPlayDeviceSubtype.AppleTv)
            throw new InvalidOperationException($"{leader.Name} does not support screen mirroring (Apple TV / AirPlay 2 TV only)");
        var address = leader.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"{leader.Name} has no IPv4 address yet");

        var credentials = _credentials.Load(leader.DeviceId);
        if (credentials is null)
        {
            if (PinPrompt is null) throw new PairingRequiredException(leader.Name);
            await PairLeaderAsync(entry, ct).ConfigureAwait(false);
            credentials = _credentials.Load(leader.DeviceId)
                ?? throw new InvalidOperationException("pairing did not produce credentials");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        timeout.CancelAfter(ConnectTimeout);
        var session = await MirrorSession.ConnectAsync(address, leader.AirPlayPort ?? 7000, credentials,
            stage => SessionStage?.Invoke(entry.Key, stage), timeout.Token).ConfigureAwait(false);

        var source = new ScreenMirrorSource();
        source.Diagnostic += d => SessionStage?.Invoke(entry.Key, $"capture: {d}");
        if (!_mirrors.TryAdd(entry.Key, new MirrorDestination(session, source)))
        {
            await session.DisposeAsync().ConfigureAwait(false);
            await source.DisposeAsync().ConfigureAwait(false);
            return;
        }

        // Mirror carries audio in the same session (Apple TV syncs A/V itself). Mute the PC
        // and feed system audio, unless audio-only to this destination is already running.
        WinPlay.Core.Audio.IAudioSource? mirrorAudio = null;
        if (session.HasAudio && !_audio.ContainsKey(entry.Key))
        {
            mirrorAudio = _mover.CreateCaptureSource();
        }
        _ = session.StartStreamingAsync(source, mirrorAudio);
    }

    public async Task StopMirrorAsync(string key)
    {
        if (_mirrors.TryRemove(key, out var m))
        {
            await m.Session.DisposeAsync().ConfigureAwait(false);
            await m.Source.DisposeAsync().ConfigureAwait(false);
        }
        // Restore the local speakers once nothing (audio or mirror) is streaming.
        if (_audio.IsEmpty && _mirrors.IsEmpty) _mover.ExitStreaming();
    }

    // ------------------------------------------------------------ shared helpers

    private IReadOnlyList<GroupSession.Member> ResolveMembers(PickerEntry entry)
    {
        var members = GroupSession.MembersOf(entry, _credentials);
        if (members.Count == 0)
            throw new InvalidOperationException($"{entry.DisplayName} has no member with an IPv4 address yet");
        return members;
    }

    private async Task<GroupSession> ConnectAsync(PickerEntry entry,
        IReadOnlyList<GroupSession.Member> members, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ConnectTimeout);
        return await GroupSession.ConnectAsync(members,
            (memberName, stage) => SessionStage?.Invoke(entry.Key,
                members.Count > 1 ? $"{memberName}: {stage}" : stage),
            timeout.Token, AirPlayStreamingSettings.LatencyFrames).ConfigureAwait(false);
    }

    /// <summary>Runs the on-screen-PIN pairing flow against the entry's leader (Apple TV) and stores the result.</summary>
    private async Task PairLeaderAsync(PickerEntry entry, CancellationToken ct)
    {
        var leader = entry.Leader;
        var address = leader.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? throw new InvalidOperationException($"{leader.Name} has no IPv4 address");

        SessionStage?.Invoke(entry.Key, $"{leader.Name} is showing a PIN — waiting for input");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PinEntryTimeout);

        using var pairing = await ReceiverPairing.BeginAsync(address, leader.AirPlayPort ?? 7000, timeout.Token)
            .ConfigureAwait(false);
        string? pin = await PinPrompt!(leader.Name).WaitAsync(timeout.Token).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(pin))
            throw new OperationCanceledException("pairing cancelled — no PIN entered");

        var credentials = await pairing.FinishAsync(pin.Trim(), timeout.Token).ConfigureAwait(false);
        _credentials.Save(leader.DeviceId, credentials);
        SessionStage?.Invoke(entry.Key, $"paired with {leader.Name} — credentials stored");
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        foreach (string key in _audio.Keys.ToArray())
            await StopAudioAsync(key).ConfigureAwait(false);
        foreach (string key in _mirrors.Keys.ToArray())
            await StopMirrorAsync(key).ConfigureAwait(false);
        _mover.Dispose();
        _lifetime.Dispose();
    }
}
