#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Krtuworks.Internal;

namespace Krtuworks
{
    /// <summary>A console's or TV's sign-in: a code shown on the device and approved on another one (the device flow through the broker).</summary>
    internal sealed class DeviceLinkSignIn
    {
        internal const string DeviceCodeGrant = "urn:ietf:params:oauth:grant-type:device_code";

        readonly Resolved opts;
        readonly IdentityState state;
        readonly TokenEndpoint endpoint;

        internal DeviceLinkSignIn(Resolved opts, IdentityState state, TokenEndpoint endpoint)
        {
            this.opts = opts;
            this.state = state;
            this.endpoint = endpoint;
        }

        internal async Task<DeviceLink> StartAsync(string? deviceName)
        {
            if (opts.DeviceClientId == null) throw new InvalidOperationException("krtuworks-config.json names no device client for this environment");
            // Starting a link is a sign-in the player starts: from here a guest being made is not used (before any wait, as in the browser sign-in).
            state.StartIntent();
            var answer = await endpoint.Token(new Dictionary<string, string?> { ["scope"] = Resolved.PlayerScope, ["device_name"] = deviceName }, "/v1/device/authorize", opts.DeviceClientId);
            if (answer.Status != 200) throw Wire.ErrorOf(answer);
            var j = answer.Json!;
            long epoch;
            using (await state.LockAsync())
            {
                // A sign-out or another sign-in after this ends it.
                var meta = await state.MetaAsync();
                meta.Epoch++;
                await state.SaveMeta(meta);
                epoch = meta.Epoch;
            }
            return new DeviceLink
            {
                Epoch = epoch,
                DeviceCode = (string)j["device_code"]!,
                UserCode = (string)j["user_code"]!,
                VerificationUri = (string)j["verification_uri"]!,
                VerificationUriComplete = (string?)j["verification_uri_complete"] ?? (string)j["verification_uri"]!,
                ExpiresIn = (int?)j["expires_in"] ?? 600,
                Interval = (int?)j["interval"] ?? 5,
            };
        }

        /// <summary>Waits for the player to approve the code on another device (RFC 8628 polling, slow_down respected).</summary>
        internal async Task<Player> FinishAsync(DeviceLink link, CancellationToken cancel)
        {
            var interval = Math.Max(1, link.Interval);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(link.ExpiresIn);
            while (DateTimeOffset.UtcNow < deadline)
            {
                await opts.Delay(TimeSpan.FromSeconds(interval), cancel);
                var answer = await endpoint.Token(new Dictionary<string, string?> { ["grant_type"] = DeviceCodeGrant, ["device_code"] = link.DeviceCode }, "/v1/device/token", opts.DeviceClientId);
                if (answer.Status == 200) return await AdoptAsync(answer, link.Epoch);
                var err = Wire.ErrorOf(answer);
                if (err.Code == "authorization_pending") continue;
                if (err.Code == "slow_down")
                {
                    interval += 5;
                    continue;
                }
                throw err;
            }
            throw new KrtuworksException("expired_token", "The code expired before it was approved.", 400);
        }

        /// <summary>The approved code's tokens become the player.</summary>
        async Task<Player> AdoptAsync(Answer answer, long epoch)
        {
            Player player;
            using (await state.LockAsync())
            {
                var meta = await state.MetaAsync();
                if (meta.Epoch != epoch) throw new KrtuworksException("context_changed", "Another sign-in started or the player signed out after this one; this one was not used.");
                var before = await state.StoredAsync();
                var next = endpoint.TokensFrom(answer.Json, "account", before, "device");
                // The tokens come first (the code is spent): a record the store refuses is owed.
                await state.AdoptAsync(next);
                await state.SaveSignInRecordAsync(meta);
                player = state.Player!;
            }
            state.Emit(new IdentityChange { Type = "signed_in", Player = player });
            return player;
        }
    }
}
