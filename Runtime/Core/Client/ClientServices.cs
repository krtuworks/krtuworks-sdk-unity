#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>What the client tells its app: each one raises one of the client's events (the listener is the app's, so a throwing one is its own problem).</summary>
    internal sealed class ClientHooks
    {
        internal Func<BugReportView, bool> BugFixed = _ => false;
        internal Func<CrashIssueView, bool> CrashFixed = _ => false;
        internal Func<bool> HasLinkReminderListener = () => false;
        internal Action<string> LinkReminder = _ => { };
        internal Action<PlatformLink> PlatformLinkNotice = _ => { };
        internal Action<PlatformSaveConflict> PlatformSaveConflict = _ => { };
        internal Action<IdentityChange> IdentityChanged = _ => { };
        internal Action<MergeSettlement> MergeSettled = _ => { };
    }

    /// <summary>
    /// Every part the client is made of, built and joined here: each part keeps its own state and code and is given only what it needs.
    /// A part that needs another gets it, or a call, in its constructor; the client's own members only forward to these.
    /// </summary>
    internal sealed class ClientServices
    {
        // The core: who plays, what is sent where, the app's settings.
        internal readonly Resolved Options;
        internal readonly IKrtuStore Store;
        /// <summary>The fence of an erasure: what is written for an erased owner is dropped.</summary>
        internal readonly ErasedOwners Erased;
        /// <summary>Who shares the device's secret store: the scope of every section that two processes could race in.</summary>
        internal readonly ProcessScope Scope;
        internal readonly IHttpTransport Http;
        internal readonly IPlatformServices? Platform;
        internal readonly Clock Clock = new Clock();
        internal readonly Stopwatch Uptime = Stopwatch.StartNew();
        internal readonly CancellationTokenSource Stopping = new CancellationTokenSource();
        internal readonly Identity Identity;
        internal readonly Api Api;
        internal readonly RemoteConfig Config;
        internal readonly SessionKeeper Sessions;
        internal readonly IPlatformIdentityBridge? IdentityBridge;

        // The queues kept per player.
        internal readonly EventQueue Events;
        internal readonly ProgressQueue Progress;
        internal readonly BugReports Bugs;
        internal readonly CrashReports Crashes;
        internal readonly Files Files;

        // What the player does in the app.
        internal readonly ProgressionTracker Levels;
        internal readonly PositionSampler Positions;
        internal readonly PresenceKeeper Presence;
        internal readonly EntitlementKeeper Licences;
        internal readonly StatsConsent Consent;
        internal readonly ClientConfig ClientConfig;
        internal readonly Telemetry Telemetry;
        internal readonly Flusher Flusher;
        internal readonly ProgressApi ProgressApi;
        internal readonly LeaderboardReads Leaderboards;
        internal readonly PlatformMirror Mirror;
        internal readonly ProfileApi Profile;
        internal readonly FileSaves FileSaves;
        internal readonly BugApi BugApi;
        internal readonly CrashApi CrashApi;
        internal readonly GuestAccount Guest;
        internal readonly LinkReminders Reminders;
        internal readonly SignIns SignIns;
        internal readonly PlayerLifecycle Lifecycle;

        // The parts the app reaches directly.
        internal readonly Economy Economy;
        internal readonly Ads Ads;
        internal readonly PlatformLinks PlatformLinks;
        internal readonly Announcements Announcements;
        internal readonly StudioServer Studio;

        readonly StatMirror? statMirror;

        internal StatMirror? StatMirror => statMirror;

        internal ClientServices(KrtuworksOptions o, ClientHooks hooks)
        {
            Options = Resolved.From(o);
            Positions = new PositionSampler(Options.PositionSampleSeconds);
            Erased = new ErasedOwners(Options.ClientId);
            Store = Erased.Guard(o.Store ?? new MemoryStore());
            var secrets = o.Secrets ?? throw new ArgumentException("Secrets is the platform's secret store (tokens and the device key)");
            Scope = ProcessScope.Of(secrets);
            Http = o.Http ?? new HttpClientTransport();
            // The platform's services (Steam) are a game's only.
            Platform = Options.Game ? o.PlatformServices : null;
            if (Platform is IPlatformStats platformStats) statMirror = new StatMirror(platformStats, () => Uptime.ElapsedMilliseconds);
            Identity = new Identity(Options, Store, secrets, Http, Clock, Platform);
            Erased.OnLearned(subject => _ = Background.Quietly(Identity.MarkDeletedAsync(subject)));
            Api = new Api(Options, Identity, Http, Clock);
            string? Subject() => Identity.Player?.Subject;
            Events = new EventQueue(Options, Store, Clock, Api, Subject);
            Progress = new ProgressQueue(Options, Store, Api, Subject);
            IdentityBridge = Options.Game ? o.IdentityBridge : null;
            var platformGivesTickets = Options.Traits.Ticket != null && Platform != null;
            Sessions = new SessionKeeper(Options, Api, Subject, platformGivesTickets ? Platform!.GetWebApiTicketAsync : (Func<Task<string?>>?)null,
                IdentityBridge != null ? SessionProofAsync : (Func<Task<JObject?>>?)null);
            Config = new RemoteConfig(Options, Api, Store);
            Sessions.CancelTicket = Identity.CancelTicket;
            Sessions.Wanted = () => Options.Sessions && Config.ModuleOn("sessions") && Config.SwitchForBuild()?.Mode != "ALL";
            Files = new Files(Options, Api, Store, Subject, () => Identity.Generation, Erased.Has, () => _ = Background.Quietly(Reminders!.RemindAsync("first_save"))) { Stop = Stopping.Token };
            Levels = new ProgressionTracker(Store, Options.ClientId, () => Subject() ?? PlayerData.Anonymous, () => Sessions.ActiveSeconds, data => Telemetry!.Track("progression", data, null, null));
            Consent = new StatsConsent(Options, Store, Api, Subject, () => Crashes!.ApplySettings());
            Bugs = new BugReports(Options, Store, Api, () => Subject() ?? PlayerData.Anonymous, Subject, report => hooks.BugFixed(report));
            Crashes = CreateCrashes(hooks, Subject);
            Presence = new PresenceKeeper(Options, Platform as IPlatformPresence, Api, Store, () => Config.ModuleOn("presence"), () => Levels.InPlay?.Level, () => Sessions.SessionActiveSeconds, line => Bugs.Log(line));
            Sessions.OnHeartbeat = () => Presence.ReapplyAuto(false);
            Licences = new EntitlementKeeper(Options, Platform as IPlatformOwnership, Api, Store, Subject);
            Sessions.OnEntitlements = Licences.FromSessionAsync;
            Economy = new Economy(Options, Api, Store, Subject, () => Identity.Generation, SessionIdAsync, Config.ModuleOn,
                Platform as IPlatformPurchases, Options.Game ? o.StoreBridge : null, Stopping.Token);
            Ads = new Ads(Options, Api, Store, Subject, SessionIdAsync, Config.ModuleOn, Options.Game ? o.AdsBridges : Array.Empty<IAdsBridge>(), Stopping.Token);
            Economy.Changed += inventory => _ = Background.Quietly(Ads.RefreshBannersAsync());
            PlatformLinks = new PlatformLinks(Api, SessionIdAsync, () => Sessions.Session);
            Studio = CreateStudio(secrets, Options.Game ? o.DeviceProofBridge : null);
            Announcements = new Announcements(Options, Store, Api, Clock, Subject, Sessions.Reference, () => ClientConfig!.GateClosed(), () => Config.ModuleOn("announcements"),
                () => Consent!.ForAnnouncements(), () => Flusher!.ScheduleSoon(), line => Bugs.Log(line));
            ClientConfig = new ClientConfig(Options, Config, Api, Subject, Sessions, Stopping.Token, Announcements.ConfigRead, () => Crashes.ApplySettings());
            Telemetry = new Telemetry(Options, Events, Bugs, Crashes, Sessions, Config, Levels, Positions, Presence, Consent);
            ProgressApi = new ProgressApi(Options, Api, Store, Progress, Sessions, Platform, () => Flusher!.ScheduleSoon(), reason => Reminders!.RemindAsync(reason));
            Leaderboards = new LeaderboardReads(Options, Api, Config, Progress);
            var cloudMirror = CreateCloudMirror(o, hooks);
            var leaderboardImport = Platform is IPlatformLeaderboards platformBoards ? new LeaderboardImport(platformBoards, Store, Options.ClientId) : null;
            Mirror = new PlatformMirror(Options, Api, Store, Sessions, Config, Platform, statMirror, cloudMirror, leaderboardImport, ProgressApi, Progress, Leaderboards,
                Subject, () => Flusher!.ScheduleSoon(), hooks.PlatformLinkNotice);
            Flusher = new Flusher(Uptime, Progress, Crashes, Bugs, Events, Announcements, Config, values => Mirror!.MirrorStats(values), reason => Reminders!.RemindAsync(reason), Subject);
            Profile = new ProfileApi(Options, Api);
            FileSaves = new FileSaves(Files, Mirror);
            BugApi = new BugApi(Config, Bugs, () => Telemetry.LevelLabel(), () => Flusher.ScheduleSoon());
            CrashApi = new CrashApi(Crashes, () => Flusher.ScheduleSoon());
            Guest = new GuestAccount(Options, Identity, Http, Clock, Sessions, () => Flusher.FlushAsync());
            Reminders = new LinkReminders(Options, Store, Identity, Config, Sessions, hooks.HasLinkReminderListener, hooks.LinkReminder);
            SignIns = new SignIns(Identity, Events, IdentityBridge, platformGivesTickets, Stopping.Token);
            Lifecycle = new PlayerLifecycle(LifecycleParts(o, hooks));
        }

        StudioServer CreateStudio(ISecretStore secrets, IDeviceProofBridge? deviceProof)
        {
            var tokens = new StudioTokens(Options, Api, Identity, Clock);
            var studio = new StudioServer(new StudioCalls(Options, Identity, Http, tokens), tokens, new ServerDeviceKey(Options, secrets), new LicenceProofs(Options, Platform, Api, deviceProof));
            Identity.Changed += _ => studio.Forget();
            return studio;
        }

        CrashReports CreateCrashes(ClientHooks hooks, Func<string?> subject) =>
            new CrashReports(Options, Store, Api, () => subject() ?? PlayerData.Anonymous, () => Identity.Generation, subject, () => Sessions.Session?.Id,
                () => Config.ModuleOn("crashReports") && Config.SwitchForBuild()?.Mode != "ALL",
                () => !Consent.OptedOut && Config.SwitchForBuild()?.Mode != "TELEMETRY",
                Config.CrashSettings, () => Telemetry.LevelLabel(), issue => hooks.CrashFixed(issue));

        CloudMirror? CreateCloudMirror(KrtuworksOptions o, ClientHooks hooks) =>
            Platform is IPlatformCloud platformCloud
                ? new CloudMirror(platformCloud, Files, Store, Options.ClientId, conflict => hooks.PlatformSaveConflict(conflict),
                    (code, slot) => Telemetry.Error($"{Options.Platform} cloud: {code} ({slot})", "other", $"sdk.{code}", true))
                : null;

        /// <summary>The one list of what the device keeps for a player: a new owner of such data is a <see cref="PlayerData"/> and a line here.</summary>
        internal PlayerData[] PlayerOwners() => new PlayerData[]
        {
            Events, Progress, Bugs, Crashes, Files, new AnnouncementsPlayerData(Announcements), Presence, Licences, Levels, Consent, Mirror, Reminders,
            new SharedOwnerRecords(Store, Options.ClientId),
        }.Concat(Economy.PlayerOwners).ToArray();

        PlayerLifecycle.Parts LifecycleParts(KrtuworksOptions o, ClientHooks hooks)
        {
            var owners = PlayerOwners();
            return new PlayerLifecycle.Parts
            {
                Options = Options, Identity = Identity, Sessions = Sessions, Config = Config, Api = Api, Stopping = Stopping.Token,
                PlayerOwners = owners,
                Erasure = new OwnerErasure(Store, Options.ClientId, Scope, Erased.FenceAsync, owners, () => Identity.Player?.Subject, Identity.ReleaseAsync),
                SweepErased = Erased.SweepAsync,
                Backoffs = new IBackoffQueue[] { Events, Progress, Bugs, Crashes },
                Announcements = Announcements, Files = Files, Economy = Economy, Ads = Ads, Presence = Presence, Licences = Licences, Bugs = Bugs, Crashes = Crashes,
                Consent = Consent, Mirror = Mirror, Flusher = Flusher, SignIns = SignIns,
                ForgetPlayer = new Action[] { Licences.Forget, Positions.Reset, ClientConfig.ForgetExperiments, Consent.Forget, Mirror.Forget, Crashes.ApplySettings },
                HasPlatform = Platform != null, HasIdentityBridge = IdentityBridge != null, AutoPlatformSignIn = o.AutoPlatformSignIn,
                Told = hooks.IdentityChanged, Merged = hooks.MergeSettled,
            };
        }

        /// <summary>The open session's id; with <paramref name="open"/>, a session is opened first when none is and sessions are wanted.</summary>
        internal async Task<string?> SessionIdAsync(bool open)
        {
            if (open && Sessions.Session == null && Sessions.Wanted()) await Sessions.OpenAsync();
            return Sessions.Session?.Id;
        }

        Task<JObject?> SessionProofAsync() => SignIns.SessionProofAsync();
    }
}
