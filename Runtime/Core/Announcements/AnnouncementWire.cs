#nullable enable
using Krtuworks.Internal;
using System;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Krtuworks
{
    /// <summary>What every announcement request says about this device: its platform, build, locale and session.</summary>
    internal sealed class AnnouncementWire
    {
        static readonly Regex LocaleTag = new Regex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*$");

        readonly Resolved opts;
        readonly Func<string?> session;

        internal AnnouncementWire(Resolved opts, Func<string?> session)
        {
            this.opts = opts;
            this.session = session;
        }

        internal string Platform => opts.Platform;
        internal string Build => opts.Build;
        internal string? Locale => opts.Locale != null && LocaleTag.IsMatch(opts.Locale) ? opts.Locale : null;
        internal string? Session => session();

        /// <summary>Adds the locale and the session to a request body (each only when there is one).</summary>
        internal void AddContext(JObject body)
        {
            if (Locale != null) body["locale"] = Locale;
            var ses = Session;
            if (ses != null) body["session"] = ses;
        }
    }
}
