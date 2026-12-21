# Krtuworks SDK for Unity

`com.krtuworks.sdk` connects a Unity game or app (Unity 2022.3 LTS or later, Unity 6 included) to Krtuworks: Krtuworks ID sign-in (guest, desktop browser, phone, console code, Steam), sessions, events and dashboards, stats, achievements and leaderboards, cloud saves, remote config and A/B tests, bug reports, crash reports (uncaught exceptions, hangs, native crashes with their dumps on Windows) and the release report.

Install it in Package Manager with **Add package from git URL**:

```
https://github.com/krtuworks/krtuworks-sdk-unity.git
```

or from [OpenUPM](https://openupm.com): `openupm add com.krtuworks.sdk`.

Save your app's `krtuworks-config.json` (the app's Credentials page in the [partner console](https://partner.krtuworks.com)) as `Assets/Resources/krtuworks-config.json`, then call `await KrtuworksUnity.InitializeAsync()` once when the game starts.

Ready-made screens for the age question, sign-in on every platform, the account chip and save conflicts:

```csharp
await KrtuworksUnity.InitializeAsync();
var ui = KrtuworksUnity.CreateUi();
await ui.EnsurePlayerAsync(); // the age screen for a new guest, then the game starts
```

Add `<krtuworks:KrtuworksSignInButton />` or `<krtuworks:KrtuworksAccountChip />` (with `xmlns:krtuworks="Krtuworks.Unity"`) to a UI document wherever the game wants them. Colours are the `--kw-*` custom properties of `.kw-root`.

Phone store, ads and game identity are opt-in. Add the scripting define symbols you need (`KRTU_MOBILE_STORE`: StoreKit 2 and Play Billing; `KRTU_MOBILE_ADS`: Google Mobile Ads with the consent form; `KRTU_MOBILE_IDENTITY`: Game Center and Play Games) and pass the bridges:

```csharp
await KrtuworksUnity.InitializeAsync(new KrtuworksUnityOptions
{
    StoreBridge = KrtuworksMobileStore.Create(),
    AdsBridges = KrtuworksMobileAds.Create(),
    IdentityBridge = KrtuworksMobileIdentity.Create(),
});
```

A feature that is off adds nothing to the build: no Java, Swift or Objective-C code, no Gradle library, no manifest or Info.plist entry. The Mobile Ads and Play Games ids go in `Assets/Resources/krtuworks-mobile.json` (a build that lacks one stops and says which); a placement's ad unit is the one set in the console, and the file's optional `interstitial`, `rewarded`, `appOpen` and `banner` units are only the fallback for a placement the console names none for. For ads on iOS, download `GoogleMobileAds.xcframework` and `UserMessagingPlatform.xcframework` from Google and put them in `KrtuworksNative/iOS` next to the `Assets` folder. Details: [partner.krtuworks.com/docs](https://partner.krtuworks.com/docs).

- Documentation: [partner.krtuworks.com/docs](https://partner.krtuworks.com/docs)
- Coding agents: [`AGENTS.md`](AGENTS.md)
- Changes: [`CHANGELOG.md`](CHANGELOG.md)
- Support: support@krtuworks.com

Licensed under the [Apache License 2.0](LICENSE). The Krtuworks name and logo are not covered by the licence ([`NOTICE`](NOTICE)).
