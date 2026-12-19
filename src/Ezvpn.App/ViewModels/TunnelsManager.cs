using System.Collections.ObjectModel;
using Ezvpn.App.Services;
using Ezvpn.Core;
using Ezvpn.Core.Interop;
using Ezvpn.Core.Ipc;
using Microsoft.UI.Dispatching;

namespace Ezvpn.App.ViewModels;

/// <summary>
/// Owns the profile list and the single active tunnel. Only one tunnel may be
/// connected at a time (mirroring the Apple app and the Rust single-instance
/// lock). The tunnel itself runs in the tunnel service
/// (<see cref="TunnelService"/>): this reacts to the events the service
/// forwards (connected, reconnecting, ended) and polls it for the status on a
/// timer, for the live details the events don't carry (uptime, the next
/// retry's countdown).
/// </summary>
public sealed class TunnelsManager : ObservableObject
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    // A resume at sign-in may come before the network is up, when a start
    // fails at once (the core's endpoint never comes online): it tries again
    // this often, for this long, then leaves the error showing.
    private static readonly TimeSpan ResumeRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ResumeRetryFor = TimeSpan.FromMinutes(5);

    private readonly ProfileStore _store;
    private readonly ResumeState _resume;
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;

    private ServiceTunnel? _session;
    // The session whose profile is remembered for the next sign-in: it is,
    // once it has connected.
    private ServiceTunnel? _rememberedSession;
    private TunnelViewModel? _active;

    // The tunnel whose start is still running in the service (setup, before
    // there is a session to poll). Tracked so Cancel works during setup and so
    // a superseded attempt is put back to Disconnected instead of being left
    // showing "Connecting…" forever.
    private TunnelViewModel? _pending;

    // Completes once every setup/teardown asked of the service so far has
    // finished: cancelled or superseded setups (including stopping the tunnel
    // they produced) and background teardowns. A new start waits on it, so it
    // never overlaps them — they share the wintun adapter, routes and the
    // core's single-instance lock. Never faults (DisposeSessionAsync swallows
    // failures and each setup completes its own gate in a finally).
    private Task _nativeWork = Task.CompletedTask;

    // Bumped on every connect attempt and every disconnect. A start that
    // returns after its generation is superseded is stale and its tunnel is
    // stopped instead of installed.
    private int _generation;

    // Set by ShutdownAsync: from then on no connect starts, so the work it
    // waits for is all there will be.
    private bool _shuttingDown;
    // Gives up the start still on its way to the service: cancelled by
    // whatever supersedes that attempt.
    private CancellationTokenSource? _setupCancel;

    // A status poll is in flight / another was asked for meanwhile.
    private bool _polling;
    private bool _pollAgain;

    private string? _serviceProblem;

    public TunnelsManager(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _store = new ProfileStore(mock: SecretStore.IsMemory);
        _resume = new ResumeState(SecretStore.IsMemory ? null : AppPaths.ResumeFile);
        AuthKeys = new AuthKeyStore(new CredentialAuthKeyStore(SecretStore.Backend), AuthKey.Check);

        foreach (var profile in _store.LoadAll())
        {
            Tunnels.Add(new TunnelViewModel(profile));
        }
        RefreshKeyNames();

        _timer = _dispatcher.CreateTimer();
        _timer.Interval = PollInterval;
        _timer.IsRepeating = true;
        _timer.Tick += (_, _) => Poll();
    }

    public ObservableCollection<TunnelViewModel> Tunnels { get; } = new();

    /// <summary>
    /// The app's shared, named auth keys. Profiles reference one by id; its
    /// secret is copied into the profile's own credential on save.
    /// </summary>
    public AuthKeyStore AuthKeys { get; }

    public TunnelViewModel? Active => _active;

    /// <summary>
    /// The tunnel that is up or on its way up — the active one, or the one still
    /// in setup. Connecting any other profile disconnects this one first.
    /// </summary>
    public TunnelViewModel? Current => _active ?? _pending;

    /// <summary>
    /// Tell every profile which other tunnel (if any) is current, so a profile's
    /// Connect can say that it will switch away from it.
    /// </summary>
    private void RefreshCurrentMarkers()
    {
        var current = Current;
        foreach (var vm in Tunnels)
        {
            vm.OtherActiveName = current is null || ReferenceEquals(current, vm) ? null : current.Name;
        }
        OnPropertyChanged(nameof(Current));
    }

    // --- Profile CRUD ---------------------------------------------------------

    /// <summary>Add a new profile with its secrets and persist it.</summary>
    public TunnelViewModel Add(TunnelProfile profile, string? relayAuthToken)
    {
        var authKey = RequireAuthKey(profile);

        // Persist both stores before touching the live model. If a credential
        // write fails, roll the profile (and any secret) back so nothing is left
        // half-created.
        _store.Save(profile);
        try
        {
            SecretStore.SaveAuthKey(profile.Id, authKey);
        }
        catch
        {
            _store.Delete(profile.Id);
            throw;
        }
        try
        {
            SetRelayToken(profile.Id, relayAuthToken);
        }
        catch
        {
            SecretStore.DeleteAuthKey(profile.Id);
            _store.Delete(profile.Id);
            throw;
        }

        var vm = new TunnelViewModel(profile);
        vm.AuthKeyName = KeyNameFor(profile);
        Tunnels.Add(vm);
        RefreshCurrentMarkers();
        return vm;
    }

    /// <summary>
    /// Persist <paramref name="edited"/> (an edited copy of the profile, see
    /// <see cref="TunnelProfile.Clone"/>) and its secrets, then make it the
    /// view model's profile. When a write fails nothing changes: the prior
    /// credentials are restored, the live profile is untouched, and the
    /// exception propagates for the editor to show.
    /// </summary>
    public void Update(TunnelViewModel vm, TunnelProfile edited, string? relayAuthToken)
    {
        if (edited.Id != vm.Profile.Id)
        {
            throw new ArgumentException("The edited profile is not this view model's.", nameof(edited));
        }
        var authKey = RequireAuthKey(edited);

        // Write the credentials first (nothing on disk changes if they fail),
        // then the profile atomically. If a later step fails, restore the prior
        // credentials so the stores can't diverge.
        var previousKey = SecretStore.LoadAuthKey(vm.Profile.Id);
        var previousRelay = SecretStore.LoadRelayToken(vm.Profile.Id);
        SecretStore.SaveAuthKey(vm.Profile.Id, authKey);
        try
        {
            SetRelayToken(vm.Profile.Id, relayAuthToken);
        }
        catch
        {
            RestoreAuthKey(vm.Profile.Id, previousKey);
            throw;
        }
        try
        {
            _store.Save(edited);
        }
        catch
        {
            RestoreAuthKey(vm.Profile.Id, previousKey);
            SetRelayToken(vm.Profile.Id, previousRelay);
            throw;
        }

        vm.ReplaceProfile(edited);
        vm.AuthKeyName = KeyNameFor(vm.Profile);
        // Other profiles name this one in their "switch from" hint.
        RefreshCurrentMarkers();
    }

    /// <summary>Disconnect (if active), then delete the profile and its secrets.</summary>
    public void Delete(TunnelViewModel vm)
    {
        Forget(vm);
        if (ReferenceEquals(Current, vm))
        {
            DisconnectInternal();
        }

        // Remove the profile, then the credentials. If credential removal fails,
        // restore the profile so we don't orphan a credential with no profile.
        _store.Delete(vm.Profile.Id);
        try
        {
            SecretStore.DeleteAuthKey(vm.Profile.Id);
            SecretStore.DeleteRelayToken(vm.Profile.Id);
        }
        catch
        {
            _store.Save(vm.Profile);
            throw;
        }

        Tunnels.Remove(vm);
        RefreshCurrentMarkers();
    }

    // --- Back on at sign-in ----------------------------------------------------

    /// <summary>
    /// Turn the remembered profile back on (see <see cref="ResumeState"/>): the
    /// one that was on when the app last ran, unless the user turned it off.
    /// The app runs at sign-in for this. A start that fails is tried again for
    /// a while, since the network may not be up yet; anything the user does
    /// meanwhile (another profile, a disconnect, Quit) ends that.
    /// </summary>
    public async Task ResumeAsync()
    {
        var id = _resume.Load();
        var vm = Tunnels.FirstOrDefault(t => t.Profile.Id == id);
        if (vm is null || Current is not null)
        {
            return;
        }
        var giveUpAt = DateTimeOffset.UtcNow + ResumeRetryFor;
        while (true)
        {
            await ConnectAsync(vm).ConfigureAwait(true);
            if (!StillResuming() || DateTimeOffset.UtcNow >= giveUpAt)
            {
                return;
            }
            // Between attempts it stays the current, connecting profile, so
            // Disconnect (window and tray) turns it off and ends the retries.
            _pending = vm;
            vm.SetConnecting();
            RefreshCurrentMarkers();
            await Task.Delay(ResumeRetryDelay).ConfigureAwait(true);
            if (!StillResuming())
            {
                return;
            }
        }

        // Up, superseded, turned off, or exiting: done.
        bool StillResuming() => !_shuttingDown && _session is null
            && (Current is null || ReferenceEquals(_pending, vm))
            && _resume.Load() == vm.Profile.Id && Tunnels.Contains(vm);
    }

    /// <summary>Whether a profile is remembered for a sign-in (read before the window exists).</summary>
    public static bool HasProfileToResume() =>
        new ResumeState(AppPaths.ResumeFile).Load() is { } id && ProfileStore.Exists(id);

    private void Remember(TunnelViewModel vm)
    {
        try
        {
            _resume.Remember(vm.Profile.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The tunnel is up; it just won't come back by itself at sign-in.
        }
    }

    private void ForgetAllBut(TunnelViewModel vm)
    {
        if (_resume.Load() is { } id && id != vm.Profile.Id)
        {
            try
            {
                _resume.Forget(id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort, as Remember.
            }
        }
    }

    private void Forget(TunnelViewModel vm)
    {
        try
        {
            _resume.Forget(vm.Profile.Id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort, as Remember.
        }
    }

    /// <summary>The current stored relay token for a profile, or null if none.</summary>
    public string? LoadRelayToken(TunnelViewModel vm) => SecretStore.LoadRelayToken(vm.Profile.Id);

    /// <summary>
    /// Re-read every profile's auth-key name from the key list — after the keys
    /// screen has been open, where a key may have been renamed or deleted.
    /// </summary>
    public void RefreshKeyNames()
    {
        foreach (var vm in Tunnels)
        {
            vm.AuthKeyName = KeyNameFor(vm.Profile);
        }
    }

    /// <summary>
    /// The secret of the key the profile selected. Saving requires a key that is
    /// still in the list — the editor enforces that, so reaching here without one
    /// is a bug rather than user error.
    /// </summary>
    private string RequireAuthKey(TunnelProfile profile) =>
        AuthKeys.Find(profile.AuthKeyId)?.Secret
        ?? throw new InvalidOperationException(
            "This profile has no auth key selected. Pick one in the profile editor.");

    /// <summary>
    /// How the UI names a profile's key: its name, or a notice when the key the
    /// profile names has been deleted from the list. The profile still connects
    /// with its own copy of the secret, but cannot be re-saved until a key is
    /// picked again. A key missing from a list that was not read in full may
    /// still be stored, so that one is not a key to replace.
    /// </summary>
    private string KeyNameFor(TunnelProfile profile) =>
        AuthKeys.Find(profile.AuthKeyId)?.Name
        ?? (AuthKeys.LoadError is null
            ? "Not in the key list — pick one in Edit"
            : "Not listed — the key list was not read in full");

    /// <summary>Persist (or clear) the optional relay token. A null/blank token
    /// deletes any stored item, so removing it in the editor removes the secret.</summary>
    private static void SetRelayToken(Guid id, string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            SecretStore.DeleteRelayToken(id);
        }
        else
        {
            SecretStore.SaveRelayToken(id, token);
        }
    }

    private static void RestoreAuthKey(Guid id, string? previousKey)
    {
        if (previousKey is not null)
        {
            SecretStore.SaveAuthKey(id, previousKey);
        }
        else
        {
            SecretStore.DeleteAuthKey(id);
        }
    }

    // --- The tunnel service ---------------------------------------------------

    /// <summary>
    /// Why the tunnel service can't be used — it isn't installed or running,
    /// or is from another build — or null when it answers. The window shows it
    /// with a "Set up service" button.
    /// </summary>
    public string? ServiceProblem
    {
        get => _serviceProblem;
        private set
        {
            if (SetProperty(ref _serviceProblem, value))
            {
                OnPropertyChanged(nameof(HasServiceProblem));
            }
        }
    }

    public bool HasServiceProblem => _serviceProblem is not null;

    /// <summary>Ask the service whether it is there, and update <see cref="ServiceProblem"/>.</summary>
    public async Task CheckServiceAsync() =>
        ServiceProblem = await TunnelService.CheckAsync().ConfigureAwait(true);

    /// <summary>
    /// Install and start the service (one administrator prompt). Returns null
    /// when it now answers, or what went wrong.
    /// </summary>
    public async Task<string?> SetUpServiceAsync()
    {
        var failure = await TunnelService.SetUpAsync().ConfigureAwait(true);
        if (failure is null)
        {
            ServiceProblem = null;
        }
        return failure;
    }

    // --- Connection lifecycle -------------------------------------------------

    /// <summary>
    /// Connect the given tunnel, disconnecting any other active one first. The
    /// service does the setup; a failure is surfaced on the view model as an
    /// error.
    /// </summary>
    public async Task ConnectAsync(TunnelViewModel vm)
    {
        // The core refuses a profile without a valid server key fingerprint:
        // never tear down a working tunnel to switch to one. Every entry point
        // shows why from the same check (TunnelViewModel.LacksServerFingerprint).
        if (_shuttingDown || vm.LacksServerFingerprint)
        {
            return;
        }
        // Another profile picked: the remembered one is off now, whether or
        // not this one connects (a resume still retrying it stops).
        ForgetAllBut(vm);

        // Switching from another tunnel: detach it now, and wait for its
        // teardown only after claiming this attempt below — they share the
        // wintun adapter and the Rust single-instance lock, so overlapping its
        // teardown with this setup would race. Detaching resets whatever is
        // pending, so it has to come before the claim.
        Task? teardown = null;
        if (_active is not null && !ReferenceEquals(_active, vm))
        {
            teardown = DisconnectAsync();
        }

        // Claim this attempt. A subsequent disconnect/reconnect bumps _generation,
        // marking the in-flight start below as stale, and cancels it. Another
        // profile still in setup is superseded: it goes back to Disconnected,
        // and its start is given up (the service stops what it had begun).
        var generation = ++_generation;
        if (_pending is not null && !ReferenceEquals(_pending, vm))
        {
            _pending.SetDisconnected();
        }
        _pending = vm;
        _setupCancel?.Cancel();

        vm.SetConnecting();
        RefreshCurrentMarkers();

        if (teardown is not null)
        {
            // The teardown can take seconds (it includes a running
            // connection-path query). Claimed first, a newer pick, a
            // disconnect or the app's exit meanwhile supersedes this attempt
            // instead of being overridden by it; whichever it was has already
            // reset this view model.
            await teardown.ConfigureAwait(true);
            if (generation != _generation || _shuttingDown)
            {
                return;
            }
        }

        // Queue behind whatever work is still in flight, and make the next
        // attempt queue behind this one (including any stale teardown).
        var previousNative = _nativeWork;
        var thisSetup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _nativeWork = Task.WhenAll(previousNative, thisSetup.Task);
        var setup = new CancellationTokenSource();
        _setupCancel = setup;

        try
        {
            // Reading the credentials and building the config can fail too (an
            // unreadable or missing auth key); keep it inside the try so it
            // surfaces as a tunnel error like any other connect failure.
            var authKey = SecretStore.LoadAuthKey(vm.Profile.Id);
            var relayToken = SecretStore.LoadRelayToken(vm.Profile.Id);
            var json = EzvpnConfig.Build(vm.Profile, authKey, relayToken);

            await previousNative.ConfigureAwait(true);
            if (generation != _generation)
            {
                // Superseded while waiting: whoever bumped the generation has
                // already reset this view model; never start at all.
                return;
            }

            // Events arrive on a background thread; hop to the UI thread
            // without waiting. The service logs the connect and each event's
            // timing (%ProgramData%\ezvpn-service\ezvpn.log).
            var name = vm.Profile.Name;
            var session = await Task.Run(() => TunnelService.StartAsync(
                name,
                json,
                ev => _dispatcher.TryEnqueue(() => OnTunnelEvent(generation, ev)),
                setup.Token)).ConfigureAwait(true);
            // The service answered: drop a "not running" shown earlier (and
            // keep saying so if it is another version's).
            _ = CheckServiceAsync();
            if (generation != _generation)
            {
                // Superseded just as the start returned (disconnected or
                // reconnected): the tunnel we got is orphaned — stop it, don't
                // install it. The next start waits for it (thisSetup completes
                // only after this).
                await DisposeSessionAsync(session).ConfigureAwait(true);
                return;
            }
            _session = session;
            _pending = null;
            _active = vm;
            OnPropertyChanged(nameof(Active));
            RefreshCurrentMarkers();
            _timer.Start();
            // An event that arrived before the session was installed was
            // dropped (no session to act on yet); catch up on the state now.
            Poll();
        }
        catch (OperationCanceledException) when (setup.IsCancellationRequested)
        {
            // Superseded while starting: whoever cancelled has already reset
            // this view model, and the connection is closed, which makes the
            // service stop whatever it had begun. The next start does not
            // wait here for that: the service makes it wait its turn.
        }
        catch (Exception ex)
        {
            if (ex is ServiceUnavailableException)
            {
                // Whatever replaced this attempt would hit the same wall: say
                // so in the window, where the fix is one button away.
                ServiceProblem = ex.Message;
            }
            else if (ex is EzvpnException)
            {
                // The core's own refusal: the service is there.
                _ = CheckServiceAsync();
            }
            // Only surface the failure on the profile if this attempt is still
            // current; a stale attempt's failure is irrelevant to whatever
            // replaced it.
            if (generation == _generation)
            {
                _pending = null;
                vm.SetError(ex.Message);
                RefreshCurrentMarkers();
            }
        }
        finally
        {
            if (ReferenceEquals(_setupCancel, setup))
            {
                _setupCancel = null;
            }
            setup.Dispose();
            thisSetup.SetResult();
        }
    }

    /// <summary>
    /// Disconnect the given tunnel if it is the current one — including while
    /// it is still in setup, so Cancel works before the session exists.
    /// </summary>
    public void Disconnect(TunnelViewModel vm)
    {
        // Turned off by the user: it stays off at the next sign-in too.
        Forget(vm);
        if (ReferenceEquals(Current, vm))
        {
            DisconnectInternal();
        }
    }

    /// <summary>
    /// Stop and tear down whatever is active without blocking the UI thread. The
    /// UI reflects "disconnected" immediately; the teardown runs in the
    /// background. Safe to call when idle.
    /// </summary>
    public void DisconnectInternal() => _ = DisconnectAsync();

    /// <summary>
    /// Detach the active session from the UI immediately, then have the service
    /// tear it down. The returned task completes when all the work begun so far
    /// has finished: this teardown (<c>ezvpn_stop</c> removes routes/adapter
    /// and can take a few seconds) and an earlier one still running. A setup
    /// still in progress is given up at once: its connection is closed, and
    /// the service stops what it had begun on its own.
    /// Await it when teardown must complete before the next step (switching
    /// tunnels, app exit); fire-and-forget otherwise.
    /// </summary>
    public Task DisconnectAsync()
    {
        var session = DetachActive();
        if (session is not null)
        {
            // A reconnect right after this must not start until the teardown is done.
            _nativeWork = Task.WhenAll(_nativeWork, DisposeSessionAsync(session));
        }
        return _nativeWork;
    }

    /// <summary>
    /// For the app's exit: refuse every connect from now on, disconnect, and
    /// complete once the service has finished the teardown (a setup still in
    /// progress is given up). The UI thread keeps pumping meanwhile. An exit that skips
    /// this still leaves nothing behind: the service stops a tunnel as soon as
    /// the app that started it is gone.
    /// </summary>
    public Task ShutdownAsync()
    {
        _shuttingDown = true;
        return DisconnectAsync();
    }

    /// <summary>
    /// Detach the active session from the UI state and return it (now orphaned)
    /// for the caller to dispose. Runs on the UI thread and does not wait on
    /// the service: it invalidates any pending <see cref="ConnectAsync"/> (via
    /// the generation bump), stops polling, and clears the active view model.
    /// </summary>
    private ServiceTunnel? DetachActive()
    {
        _generation++;
        _timer.Stop();

        var session = _session;
        _session = null;

        var previous = _active;
        _active = null;
        OnPropertyChanged(nameof(Active));
        previous?.SetDisconnected();

        // A tunnel still in setup is cancelled too: its start is given up, and
        // the generation bump above disowns one that has just returned.
        _setupCancel?.Cancel();
        var pending = _pending;
        _pending = null;
        pending?.SetDisconnected();

        RefreshCurrentMarkers();
        return session;
    }

    /// <summary>
    /// Stop a session's tunnel and wait for the service to finish the
    /// teardown. Never faults (<see cref="ServiceTunnel.DisposeAsync"/> swallows
    /// failures: a lost service has stopped the tunnel already).
    /// </summary>
    private static Task DisposeSessionAsync(ServiceTunnel session) =>
        Task.Run(async () => await session.DisposeAsync().ConfigureAwait(false));

    /// <summary>
    /// Snapshot how <paramref name="vm"/>'s running tunnel reaches the server,
    /// for the "Connection path…" dialog; null when it is not the active tunnel
    /// or the snapshot is unavailable. The service waits on the custom relays'
    /// health requests for it, and finishes a query in flight before it tears
    /// the tunnel down.
    /// </summary>
    public async Task<ConnPathSnapshot?> QueryConnPathAsync(TunnelViewModel vm)
    {
        if (_session is not { } session || !ReferenceEquals(_active, vm))
        {
            return null;
        }
        return await session.TryGetConnPathAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// React to the session's events (on the UI thread). Ignored unless the
    /// session of <paramref name="generation"/> is still the installed one.
    /// </summary>
    private void OnTunnelEvent(int generation, EzvpnEvent ev)
    {
        if (generation != _generation || _session is null)
        {
            return;
        }
        if (ev.Kind == EzvpnEventKind.Ended)
        {
            OnRunEnded(ev.Message);
        }
        else
        {
            // Connected / reconnecting: refresh at once rather than at the next tick.
            Poll();
        }
    }

    /// <summary>
    /// Fetch the status and apply it. One request at a time: a poll asked for
    /// while another is in flight (an event arriving mid-tick) runs right after
    /// it, so the state shown is never older than the last event.
    /// </summary>
    private async void Poll()
    {
        if (_polling)
        {
            _pollAgain = true;
            return;
        }
        _polling = true;
        try
        {
            do
            {
                _pollAgain = false;
                if (_session is not { } session || _active is null)
                {
                    return;
                }
                var status = await session.TryGetStatusAsync().ConfigureAwait(true);
                if (!ReferenceEquals(session, _session) || _active is null)
                {
                    // Disconnected or switched while asking: the answer is
                    // about a tunnel no longer shown.
                    continue;
                }
                // Normally the Ended event got here first; these cover an
                // Ended that arrived before the session was installed: the
                // core's own, which the status still tells, and a lost
                // service, which leaves no status to ask for.
                if (status is { IsStopped: true })
                {
                    OnRunEnded(status.StopReason);
                    return;
                }
                if (status is null && session.IsLost)
                {
                    OnRunEnded(ServiceTunnel.LostMessage);
                    return;
                }
                _active.ApplyStatus(status);
                if (_active.State == ConnectionState.Connected && !ReferenceEquals(_rememberedSession, session))
                {
                    _rememberedSession = session;
                    Remember(_active);
                }
            }
            while (_pollAgain);
        }
        finally
        {
            _polling = false;
        }
    }

    /// <summary>
    /// The core stopped trying for good, or the service went away. Either has
    /// already torn the tunnel down; close the session like a disconnect, but
    /// leave the tunnel showing why it stopped instead of "Disconnected".
    /// </summary>
    private void OnRunEnded(string? reason)
    {
        var vm = _active;
        if (vm is null)
        {
            return;
        }
        _ = DisconnectAsync();
        vm.SetStopped(reason);
    }
}
