#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Krtuworks
{
    /// <summary>What kind of device a platform is.</summary>
    public enum PlatformKind
    {
        Desktop,
        Phone,
        Console,
        Web,
    }

    /// <summary>How a player of the platform signs in with Krtuworks ID: the system browser and a loopback return, the platform's authentication session, a code shown on another device, or the page the game runs in.</summary>
    public enum PlatformSignIn
    {
        Browser,
        App,
        DeviceCode,
        Page,
    }

    /// <summary>How the platform sells: not at all, through its own overlay that approves an order (<see cref="IPlatformPurchases"/>), or through a store bridge (<see cref="IMobileStoreBridge"/>).</summary>
    public enum PlatformSale
    {
        None,
        Overlay,
        Store,
    }

    /// <summary>The ticket a platform gives to prove who is playing, and the words the server uses about it.</summary>
    public sealed class PlatformTicket
    {
        /// <summary>The token endpoint's grant type that takes the ticket.</summary>
        public string GrantType = "";
        /// <summary>The member of a session's platform proof that carries the ticket.</summary>
        public string ProofField = "";
        /// <summary>The error code for the platform being out of reach: the SDK raises it when the platform gave no ticket, and the server answers it when it could not open an order with the platform.</summary>
        public string UnavailableCode = "";
        /// <summary>The server's answer when the app has no setup for the ticket: the guest then plays with the device key.</summary>
        public string NotConfiguredCode = "";
        /// <summary>The platform as a player reads it, for messages.</summary>
        public string Label = "";
    }

    /// <summary>
    /// What the SDK reads from a platform's name. Every decision about a platform asks one of these fields, never the name; a
    /// platform module adds its row with <see cref="Platforms.Register"/>.
    /// </summary>
    public sealed class PlatformDescriptor
    {
        /// <summary>The platform's name as the server knows it (`STEAM`, `IOS`).</summary>
        public string Name = "";
        public PlatformKind Kind = PlatformKind.Desktop;
        public PlatformSignIn SignIn = PlatformSignIn.Browser;
        /// <summary>The ticket the platform gives; null when it gives none.</summary>
        public PlatformTicket? Ticket;
        public PlatformSale Sale = PlatformSale.None;
        /// <summary>The server reads the player's licences (the game and its DLCs) from the platform.</summary>
        public bool Licences;
        /// <summary>The platform proves the player by its attestation of a genuine copy on a genuine device (an <see cref="IDeviceProofBridge"/>), not by a licence ticket.</summary>
        public bool DeviceProof;
        /// <summary>The platform needs its module's services (<see cref="IPlatformServices"/>) next to the SDK; the validator reports them missing.</summary>
        public bool NeedsServices;

        /// <summary>The traits of a platform nobody registered: it is reported as itself and has no ticket, sale or licences.</summary>
        internal static PlatformDescriptor Unknown(string name) => new PlatformDescriptor { Name = name };
    }

    /// <summary>The name a platform adapter answers to. An adapter that does not say is a 1.2.0 one, and the only 1.2.0 adapter was Steam's.</summary>
    public interface IPlatformNamed
    {
        string PlatformName { get; }
    }

    /// <summary>The table of platforms: one row per platform, added by the platform's own module.</summary>
    public static class Platforms
    {
        /// <summary>The name of an adapter that does not name itself.</summary>
        internal const string UnnamedAdapter = "STEAM";

        static readonly object gate = new object();
        static readonly List<PlatformDescriptor> rows = new List<PlatformDescriptor>();

        static Platforms()
        {
            var steamTicket = new PlatformTicket
            {
                GrantType = "urn:krtuworks:params:oauth:grant-type:steam-ticket",
                ProofField = "steamTicket",
                UnavailableCode = "steam_unavailable",
                NotConfiguredCode = "steam_not_configured",
                Label = "Steam",
            };
            Register(new PlatformDescriptor { Name = "STEAM", Kind = PlatformKind.Desktop, SignIn = PlatformSignIn.Browser, Ticket = steamTicket, Sale = PlatformSale.Overlay, Licences = true, NeedsServices = true });
            Register(new PlatformDescriptor { Name = "EPIC" });
            Register(new PlatformDescriptor { Name = "XBOX", Kind = PlatformKind.Console, SignIn = PlatformSignIn.DeviceCode });
            Register(new PlatformDescriptor { Name = "PLAYSTATION", Kind = PlatformKind.Console, SignIn = PlatformSignIn.DeviceCode });
            Register(new PlatformDescriptor { Name = "NINTENDO", Kind = PlatformKind.Console, SignIn = PlatformSignIn.DeviceCode });
            Register(new PlatformDescriptor { Name = "IOS", Kind = PlatformKind.Phone, SignIn = PlatformSignIn.App, Sale = PlatformSale.Store, DeviceProof = true });
            Register(new PlatformDescriptor { Name = "ANDROID", Kind = PlatformKind.Phone, SignIn = PlatformSignIn.App, Sale = PlatformSale.Store, DeviceProof = true });
            Register(new PlatformDescriptor { Name = "WEB", Kind = PlatformKind.Web, SignIn = PlatformSignIn.Page });
            Register(new PlatformDescriptor { Name = "WINDOWS" });
            Register(new PlatformDescriptor { Name = "MACOS" });
            Register(new PlatformDescriptor { Name = "LINUX" });
        }

        /// <summary>Adds a platform; a second row of the same name replaces the first. Disposing the result takes the row out again.</summary>
        public static IDisposable Register(PlatformDescriptor descriptor)
        {
            if (string.IsNullOrEmpty(descriptor.Name)) throw new ArgumentException("A platform has a name", nameof(descriptor));
            lock (gate)
            {
                rows.RemoveAll(r => r.Name == descriptor.Name);
                rows.Add(descriptor);
            }
            return new Removal(descriptor);
        }

        sealed class Removal : IDisposable
        {
            readonly PlatformDescriptor row;

            internal Removal(PlatformDescriptor row) => this.row = row;

            public void Dispose()
            {
                lock (gate) rows.Remove(row);
            }
        }

        /// <summary>The row of a platform, or null for one nobody registered.</summary>
        public static PlatformDescriptor? Find(string? name)
        {
            lock (gate) return rows.FirstOrDefault(r => r.Name == name);
        }

        /// <summary>The names of every registered platform, in registration order.</summary>
        public static IReadOnlyList<string> Names()
        {
            lock (gate) return rows.Select(r => r.Name).ToList();
        }

        /// <summary>The traits of a platform: its row, or the traits of an unknown platform (reported as itself, nothing switched on).</summary>
        internal static PlatformDescriptor Traits(string? name) => Find(name) ?? PlatformDescriptor.Unknown(name ?? "");

        /// <summary>The name an adapter answers to.</summary>
        public static string NameOf(IPlatformServices services) => services is IPlatformNamed named ? named.PlatformName : UnnamedAdapter;
    }
}
