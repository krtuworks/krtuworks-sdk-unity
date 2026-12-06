# Changelog

All notable changes to `com.krtuworks.sdk`. Versions follow semantic versioning; a breaking change is marked **Breaking**.

## Unreleased

## 1.2.0 - 2026-12-06

### Added
- Economy (`krtu.Economy`): `GetInventoryAsync()` reads the player's slots, waiting abilities, wallets, owned items and season and keeps a copy on the device; `GetKeptInventoryAsync()` gives that copy with `Stale` set (for showing only); the `Changed` event is raised each time a server answer replaces it. Answers are kept in the order their requests started: a late answer to an older read never takes back a newer balance or slot. Balances are decimal text: show them as they are and never do arithmetic on them as numbers. Requests that overlap, even from two clients sharing one store, make the copy read again, and an answer whose balance may be the older one is reported as stale until that read has answered. An answer to a read during which a fill succeeded may predate the fill: it replaces nothing and leaves the copy marked to be read again until a read that started after the fill has answered.
- `GetCatalogAsync()`: every product with its contents and, in a Steam session linked to the player's account, the offer for the player's wallet (`OfferId`, `Price` with `AmountMinor` and `CurrencyDecimals`), or why it cannot be bought (`Unavailable`).
- `PurchaseAsync(productKey, offerId, language)`: the whole real-money purchase on Steam. It opens the purchase, waits for the Steam overlay's answer, sends it and follows the purchase until it ends. The result is a final status, or `PENDING` when it is not known yet; the next launch settles every purchase the device started and never cancels one. `offer_changed` comes back with the new offer. A second call for the same player while one runs is refused with `purchase_in_progress`. If the player changes during the purchase it ends with `context_changed` and Steam's answer is not sent.
- The purchase steps on their own: `StartPurchaseAsync`, `SendAuthorizationAsync`, `SyncPurchaseAsync`, `CancelPurchaseAsync`; and the reads `GetPurchaseAsync`, `GetPurchasesAsync`. `PurchaseStatuses` lists the statuses. The order was not completed when the status is `NOT_COMPLETED`: show the player `Purchase.SupportUrl`.
- `FillSlotAsync(index, itemKey)`: buys an ability with tokens into an empty slot, for the slot version the inventory showed. A repeat of a fill whose answer was lost is charged nothing (`Replayed`). On `slot_version_stale` the inventory is read again before the error reaches the game. A fill that may have reached the server (a cut or missing answer, a timeout, a 5xx) marks the kept copy to be read again and counts as a write for the reads in flight, as a successful fill does; the mark clears only with a read that started afterwards. A refusal the server answered (4xx) does not. A read's answer and the check whether a fill finished during it are now decided in one step, so a fill that finishes just then can no longer let an older answer replace the newer copy.
- A fill whose answer was lost is sent again by the SDK itself, with the same request id, slot version and item, until the server's terminal answer is known: it answers the stored result when it processed the first send (charged once, `Replayed`) and performs the fill when the first never arrived. A refusal (4xx) ends it. The fill stays pending per player and slot (dropped when that player signs out); a second `FillSlotAsync` of the slot joins it, another item waits for it. Until it ends, no read of the inventory is taken as fresh (`Stale` stays true, the copy stays marked), so a read that found the slot empty before a late commit is never shown as current. If the repeats run out, the error reaches the game and the next `GetInventoryAsync` or `FillSlotAsync` of the slot sends it again.
- A slot fill is written to the store before its first send and removed on the terminal answer, so a process killed before any answer leaves it: the next start (or the next `GetInventoryAsync()` or `FillSlotAsync` of any client sharing the store) sends the same request again if it is younger than 10 minutes (`KrtuworksOptions.PendingFillMaxAgeMs`); an older one is dropped and the inventory is read for the server's truth. While a fill is pending its slot has `PendingFill` set (in `GetInventoryAsync()`, `GetKeptInventoryAsync()` and `Changed`) so the game can show "result pending"; no read is fresh until it ends.
- A pending fill's age limit (10 minutes, `PendingFillMaxAgeMs`) is checked before every send of the repeat loop, not only when the record is opened: a fill that would be sent after the limit ends with `fill_expired`, its record is removed and the inventory is read for the server's truth. A record dated in the future (the device clock was set back) counts as expired. The choice of a slot's fill and the claim of its record are one step under the store lock: two clients sharing a store never send two fills for one slot; a fill of another item waits for the pending one and never replaces its record, one of the same item joins it.
- A fill that ends with `fill_expired` reads the inventory once, independently and without sending the fill again, so `Changed` receives the server's state; the error is the same, and if that read fails the copy stays marked stale.
- `IPlatformPurchases`, implemented by `SteamAchievementSync` and the Steamworks.NET adapter (`MicroTxnAuthorizationResponse_t`). An answer that comes before the game waits for it is kept for 15 minutes; an answer for another AppID is dropped.
- `ISteamAppId`, an optional interface for a Steam backend: the game's AppID (`SteamUtils.GetAppID()`). The Steamworks.NET adapter implements it. A backend of your own without it keeps working; only real-money purchases are refused (`platform_not_supported`), because Steam's answers could not be told from another app's.
- `purchases` in the module switches.
- Announcements (`krtu.Announcements`, the `announcements` module): `GetPopupAsync()` gives the window's pages for a cold launch (the launch's own read, if it answered within 3 seconds; never from the copy; nothing while a gate screen is up, offline or with the module off) and, at a later natural pause, only announcements that were not a page yet in this launch. `GetInboxAsync()` gives the "Announcements" section, revalidated with its ETag (a late answer to an older read never brings back what a newer one removed); offline it is the kept copy with `Stale` set, without what passed its own end, and nothing once older than the server's `offlineDays`.
- `Announcements.UnreadCount` and the `Changed` event: the section's unread badge (0 while the module is off).
- `MarkOfferedAsync(ids)`, `MarkSeenAsync(id, surface)`, `ClickAsync(id, surface)` and `CloseAsync(ids, surface)` record what the player did. They wait on the device and are sent with the rest, in pieces the server allows, one request at a time; a close or a click is never dropped for room, and only the pages the player looked at are closed. Each event carries the player's statistics choice and its version as this device last read it (unknown counts in no statistics).
- `OpenWindow(pages)` and `OpenInbox(items)` give an open screen (`AnnouncementScreen`) that checks its announcements while it is open (a withdrawn, scheduled, ended or hidden one leaves, a changed one updates, one that could not be confirmed keeps its place with its button off) and asks the server before a button opens anything (`PressAsync(id)`: at most 2 seconds, the current target; a screen gives at most one action and closes with it; a press before the screen's first check waits for it, then carries on; a press the server does not answer in time leaves that announcement's button off, `Uncertain(id)`). `Confirmed(id)` tells whether the screen's check has confirmed an announcement. `CheckAsync(items)` asks the same for a screen the game draws itself.
- `announcements` in the module switches; `SendResult.Announcements` counts the announcement events sent.
- Ready-made announcement screens: `ShowAnnouncementsAsync()` opens the launch window (one window, its pages a carousel with arrows, dots, swipe, Left/Right and LB/RB; one close: ×, Esc or B; each page's one button) and `ShowAnnouncementInboxAsync()` the "Announcements" section (the list with unread ones marked, one announcement read in full, an offline copy marked "May be out of date" with its buttons off). Both give back the pressed button's action: an https address is already open in the browser, a deep link is the game's to follow. The window takes each page's height up to the screen, waits up to 3 seconds for the first page's picture, ignores A and Enter for half a second after it appears, shows controller glyphs only after controller input, and greys a button with "May be out of date" when the server does not answer. A host of your own draws them by implementing `IUiAnnouncementHost` (the screen comes as `IAnnouncementScreen`).
- Ready-made screens: `Scale` option (`KrtuworksUnityUiOptions`): 1 is the size made for a 1280x800 screen; unset, the screens follow the screen size. Whatever the scale, the smallest text never goes under the Steam Deck minimum. `Theme`: `Dark` (the default) or `Light`.
- `KrtuworksServerBots` (dedicated server builds and the editor only, `UNITY_SERVER`; a player build does not contain it): draws bots from the bot pool with the app's server credential (`ServerCredential`). `DrawAsync(BotDrawInput)` gives `BotDrawResult` (`DrawId`, `Bots`, `Requested`, `Available`); every error carries the draw's id (`KrtuworksServerBots.DrawIdOf(error)`), so a call that got a network error or a 503 is repeated with that `DrawId` and returns the same bots.

### Fixed
- Ready-made screens were sized for a 1280x720 canvas with fixed small text: on a Steam Deck (1280x800) their smallest text (labels, dates, the account chip's second line, controller hints) was 11.6 to 13.7 px, under Valve's Deck Verified minimum. Every text is now at least 17.5 px at 1280x800, and the screens grow with the screen like a game's interface. They are about a fifth larger than before.
- The estimate of the server's clock no longer goes backwards: an answer to an earlier request that arrives after a later one's no longer replaces the offset the later one taught (it made offline expiry and copy age read late by the network delay).
- A session open requested right after a close, while an earlier open was still on its way, gave no session on Unity's main thread (the open waited for by the second caller was the closed one's) instead of opening fresh; the session then came a round later. It now opens at once, on any thread.

## 1.1.1 - 2026-12-04

### Fixed
- 1.1.0 did not compile in Unity: `KrtuworksRunner` named `GraphicsDeviceType` without its namespace (`UnityEngine.Rendering`). Projects on 1.1.0 should move to this version.

## 1.1.0 - 2026-12-02

### Added
- Crash reports (the `crashReports` module). Exceptions the game does not catch (the Unity log's exceptions, unhandled exceptions and unobserved task exceptions) are reported by the SDK; `ReportCrashAsync(exception, new CrashReportInput { Handled, Level, Position })` reports one the game caught. The crash itself (its type, message, stack, device, memory, build) always goes; the level, the place, the last events and log lines only while the player's statistics are on. A report waits on the device and is sent when it can be, like a bug report. Turn the automatic capture off with `CaptureCrashes = false` in `KrtuworksUnityOptions`.
- Pictures: while the player's statistics and the studio's crash media are on, a crash report carries a screenshot and the last 15 seconds as small frames (1 or 2 a second, the studio's choice), when the server asks for them. A frame older than 15 seconds (after time in the background) is left out, and so is a picture drawn while another player signed in.
- Hangs: a main loop that stops for the studio's threshold (5 seconds by default) while the app is in front is reported, at most once a minute (not in WebGL builds).
- Native crashes in Windows standalone builds: the player's crash folder is found at the next launch and reported as a native crash, then its minidump is sent when the server asks for it; the folder is removed once the dump is taken or refused for good.
- `CrashedLastTime`: how the last launch ended when the app ended in front of the player without closing, and `CrashLoop` when two launches in a row ended so within their first 30 seconds. Such a launch is reported only with evidence: a native dump, or a low-memory warning just before the end (reported as out of memory).
- `MyCrashesAsync()` and `CrashFixed`: the player's crash issues and the build a fix shipped in, told once.
- The validator sends a test crash (`crash_report`).
- Ready-made screens: after the game closed unexpectedly in front of the player, the next launch asks in a corner what they were doing; the answer goes as a `CRASH` bug report (`CrashScreen`, "What happened?"). Once per crash, not in a crash loop, not while bug reports are off. `CrashedLastTime.Subject` and `SessionId` are the player and the session of that launch; the answer names the session (`BugReportInput.CrashSessionId`), so the crash's issue lists it. Turn it off with `AskAfterCrash = false`; a game drawing its own screens gets it by also implementing `IUiCrashHost` (`AskCrash()`, and `Notice(text)` for "Sent. Thanks.") on its host.

### Changed
- A new guest accepts the current terms `TERMS:v1 PRIVACY:v2` (the Privacy Notice's version 2). A new guest of an earlier SDK version is refused with `terms_required`, which names them; a device that already played is not asked again.
- The validator's `sentry` check is now `crash_report`.
- `FlushAsync` also sends crash reports (`SendResult.Crashes`), and `WaitingAsync` counts them (`CrashReports`).

## 1.0.24 - 2026-11-29

### Changed
- No change in this package: the SDK packages share one version, and this one fixes the Krtuworks plugin for Unreal Engine.

## 1.0.23 - 2026-11-29

### Fixed
- Two calls to `MyBugReportsAsync` at once no longer raise `BugFixed` twice for the same fix.

## 1.0.22 - 2026-11-29

### Fixed
- A `MyBugReportsAsync` whose device record was read while the player changed no longer tells `BugFixed` the first player's fix while the next one plays, and no longer counts it as told: the first player hears it when they are back. The call itself ends with `context_changed`.
- The statistics choice is saved on the device in order: a save started by an earlier read can no longer land after the player's newer choice from `SetTelemetryOptOutAsync` (with a store that may finish writes out of order).

## 1.0.21 - 2026-11-28

### Fixed
- A statistics choice read from the device that came back after the player changed (or after the choice was set) is no longer applied: it could turn statistics back on for a player who had turned them off. This covers `GetTelemetryOptOutAsync` and the read made when a player arrives.
- `SetTelemetryOptOutAsync` keeps the choice with the player who made it: a player who signed in while it was being saved keeps their own.

## 1.0.20 - 2026-11-28

### Fixed
- A `SignOutAsync` that finished after a new sign-in no longer tells `IdentityChanged` `signed_out` for it. The notice came after the old token's revocation, so it could reach the game while the new player was signed in, and the SDK then ended that player's session and forgot their choices (a player who had turned statistics off was counted again). It is now told as the old player is forgotten, before the new sign-in.
- A `SignOutAsync` that met a new sign-in of the same player no longer ends that sign-in's session. 1.0.19 kept the new sign-in's tokens but still ended the session, which stayed closed until the next config refresh.

## 1.0.19 - 2026-11-28

### Fixed
- `SignOutAsync` now signs out the sign-in it was called for. Before, a sign-in made while it was still sending the queue was signed out with it (another player, or the same player signing in again). That sign-in now stays, with its session; the earlier sign-in's refresh token is still revoked. A token refresh meanwhile is the same sign-in and is signed out as before.

## 1.0.18 - 2026-11-28

### Fixed
- Starting a sign-in for a playing guest whose proof cannot be made (offline, refused) now throws `guest_carry_failed` and starts nothing. Before, it went on without the guest and the guest's progress could be left behind. Retry, or sign in on purpose with `carryGuest: false`. A sign-out or another sign-in made while the proof is awaited wins: this sign-in then fails with `context_changed`.
- A 401 `account_merged` or `account_deleted` that answers the call retried after a token refresh now marks the identity, as the first answer does. Before, only the first answer was read.

## 1.0.17 - 2026-11-27

### Fixed
- The device model is cut to 80 characters, the most the server takes (it was 120): a longer model made every session open and every bug report be refused as a bad request. The core now also trims and cuts every device part and the language tag to the server's limits whatever the game passes in.
- The next player on Steam has their achievements lined up with Steam as well. Before, the lining up ran once per launch, so a second player signing in during the same launch was not synced.
- A stat Steam refuses is asked about again after 5 minutes (a stat published on Steam since then is mirrored from then on). Before, it was left alone until the game restarted.
- A response whose body was cut short (`UnityWebRequest` `DataProcessingError`) is a `network_error`, like a lost connection, instead of being read as the server's answer.

## 1.0.16 - 2026-11-27

### Fixed
- A licence the server confirmed for one player no longer lands in the next player's licences when the player changes while the kept list is still being read, and a licence refresh answered after the player changed is dropped. `ownsDlc` could answer true for a DLC the new player does not own.

## 1.0.15 - 2026-11-27

### Fixed
- Switching the `sessions` module off, or the build off altogether (`ALL`), while the session open is still on its way now ends the session the late answer names and sends no heartbeat. Before, the late answer opened the session and it kept its heartbeats until a later config read. A failed open waiting for its retry stops as well.
- Switching the build off altogether (`ALL`) now also ends an open session at the next config read, as switching the `sessions` module off does.

## 1.0.14 - 2026-11-27

### Fixed
- A session whose open was still on its way when the player left or the SDK closed it no longer blocks the next one: opening again after the close starts a fresh session instead of returning the answer of the closed one.
- A refresh the server refused because the app is frozen (`app_suspended`) keeps queued items and waits 15 minutes, as for the other refusals that can lift. Before, it was retried on the short growing backoff.
- Events refused because the app does not ship on the platform yet (`platform_not_registered`) are kept and sent again after the 15 minute wait, so they arrive once the platform is added. Before, the whole batch (up to 500 events) was dropped. The on-device limits (50 000 events, 20 MiB, 30 days) still apply.

## 1.0.13 - 2026-11-27

### Fixed
- Switching the `sessions` module on or off takes effect on the next config read, with no new build: on opens the player's session, off ends it and its heartbeats.

## 1.0.12 - 2026-11-26

### Changed
- No change in this package: the SDK packages share one version, and this one fixes the JavaScript SDK in the browser.

## 1.0.11 - 2026-11-26

### Added
- `SamplePosition(position)`: the game reports where the player is as often as it likes; at most one `position_sample` per `PositionSampleSeconds` (default 10) of active play goes out with the seconds since the one before, for the time heat map.

### Fixed
- The `position_sample` event belongs to its own module switch, `positions`, as on the server, and only a game sends it. Before, the SDK counted it as one of the app's own events: with `customEvents` off it was dropped, and with `customEvents` on it was sent even while the server's switch was off.

## 1.0.10 - 2026-11-26

### Fixed
- Two settings saves started back to back can no longer land in the wrong order. Before, a large save started first could be stored after a smaller save started later, and the older settings replaced the newer ones on the server.
- Phone sign-in on Android: a late return from an earlier sign-in is no longer taken as the answer to the sign-in now waiting. Before, only the app's return scheme was checked, so the earlier sign-in's return could complete the new one with the wrong result.

## 1.0.9 - 2026-11-26

### Fixed
- An A/B group's value (`Value`) is used only while the `abTests` module is on; switching the module off now gives the config's own value.
- A new player starts without the last player's A/B values and statistics choice (an answer that arrives after the player changed is not applied); before, `Value` and `Track` kept the previous player's until fresh answers came.
- `ShutdownAsync` while a session open is still on its way: the late answer no longer brings the session back, and the session it names is ended.

## 1.0.8 - 2026-11-26

### Fixed
- A failure of the player's token no longer drops what is queued. Before, a refresh the server refused with `app_suspended` (HTTP 400) made the events, bug-report and save queues treat their own item as refused and delete it. Errors raised while getting or refreshing the token are now told apart from a refusal of the body, and every queue keeps its item and backs off.
- What is queued waits for a refusal that can lift. `app_suspended`, `account_merged`, `account_merging`, `sanctioned`, `account_deletion_pending`, `switched_off` and `module_disabled` keep the event batch, the bug report with its screenshot, the save (a merged account's save stays for `AdoptWaitingSaveAsync` / `DiscardWaitingSaveAsync`) and the progress op, and the queue waits for `Retry-After`, otherwise 15 minutes (the network coming back tries at once). Only a refusal of the body itself drops it. Before, a save refused with one of these codes was deleted.
- A 401 `account_deleted` signs the player out (`IdentityChange` `signed_out`, `Reason` `account_deleted`) and drops that player's queues; before, the queues retried forever.
- A bug report's screenshot answered 409 `app_transferring` or `account_merging` is kept and sent again; before it was deleted although the report was accepted. A stored screenshot that cannot be read back costs only the screenshot, and a failure inside one queue no longer stops the others in the same flush.
- A 200 answer for the remote config that is not a JSON object (a captive portal's page) is a failed fetch: the kept copy stays and nothing is stored. Before, it replaced the kept config with an empty one, which switched every module the owner had turned off back on.
- A failed session open is tried again (after the server's wait, else a growing wait up to 5 minutes, and at once when the network returns); before, the run went on with no session. An open still running for the previous player no longer hands the next player a session of nothing.
- Settings saves (`SaveSettingsAsync`) are written at most once per slot every 30 seconds, the newest content wins, and what waits is written when the app pauses or ends. A save the server rate-limited (`too_many_writes`) is sent again when the limit passes instead of at the next save or launch.
- A save sent again after a lost answer that the server rejected as a conflict now carries the slot's current version in `Details["current"]`, so the choice screen can open.
- `ui.SaveAsync` without a base version writes without a check; before it failed with `file_conflict` on any slot that already had a save. The save choice screen marks the newer save by the server's clock, not the device's.
- The platform mirror (Steam Cloud) works for the player it started for: when another player signs in meanwhile, nothing of that sync is read or written for them.
- A player waiting to be deleted sees "This account is waiting to be deleted" with the account page, not a retry loop.
- A returning Steam player on a new PC signs in without the age screen: the server decides, and the age screen shows only when it says the Steam account is new. A Steam ticket that was got but never sent (the proof or the credentials failed first) is cancelled.
- A guest's age answer the server refuses for good (`too_young`, an invalid date) is no longer kept to be sent at every launch, and accepting newer terms updates a kept request.
- An open level attempt belongs to the player who started it: after a player change `LevelComplete` and `LevelFail` tell nothing under the new player's name.
- Retry-After given as an HTTP date, the age limit of queued events and the screens' "newer" marks use the server's clock, not the device's. An event made while the device clock was wrong is no longer aged out.
- Events the store refused to write are kept in memory for the next write instead of being lost.
- The desktop sign-in's loopback receiver lets go of a connection that sends nothing (a browser's idle pre-connect) after 5 seconds, and cancelling closes it, so the real request behind it is served.
- A sealed secret file store used by several threads on its first use no longer reads one of its two keys before the other exists.
- An iOS Keychain item that could not be deleted is reported (`secret_storage_unavailable`) instead of leaving a token that comes back at the next launch. An Android Keystore key that is permanently unusable is replaced by a new one instead of leaving secret storage unavailable for good.
- `KrtuworksUnity.InitializeAsync` no longer keeps a failed start for good (a missing config), and with Enter Play Mode's domain reload switched off each Play session starts clean instead of returning the last session's client.
- A player who signed out in another process is told about it (`IdentityChange` `signed_out`) when the SDK next needs their token. Sign-in records nobody came back to are removed when another sign-in starts.

### Added
- `IdentityChange` types `merging` and `merging_ended`: told once when the server starts answering a player's calls with 409 `account_merging`, and once when the first call is answered after it. Nothing else changes while it lasts.
- `firstLaunch: "online"` in `krtuworks-config.json`: when there is no player and no kept config and the server cannot be reached at the first launch, `KrtuworksClient.State` is `first_launch_offline` (`StateFirstLaunchOffline`) until a config fetch succeeds; the ready-made screens show a connect screen with Try again. Without the option the first launch stays offline-first (`State` is `ready`).
- `KrtuworksClient.SaveFileAsync(slot, bytes)` saves a SAVE or PROFILE slot without a check against the slot's current version.
- `IPlatformTicketCancel`: a platform adapter that can take back a ticket the SDK got and never sent (the Steam adapter does, with `CancelAuthTicket`).

## 1.0.7 - 2026-11-25

### Fixed
- A bug report carries only its own player's recent events, log lines and frame rate. Before, after a switch to another account in the same run, the new player's report took the previous player's events and log lines too. What was recorded before anyone signed in goes to the first player, like the events queue.
- A different player signed in by another tab or instance sharing the same storage is now taken up like a sign-in here: the identity change is reported and a session opens for that player. Before, the SDK switched to that player silently. A plain token refresh by another tab stays silent.
- The events and log lines a bug report attaches are now limited in bytes, not characters, so a report in Chinese, Japanese or other multi-byte text stays under the server's size limit. Before, such a report could be refused as too large and dropped.

## 1.0.6 - 2026-11-25

### Fixed
- The save screens answer only for the player who opened them. Before, when the player signed out or another account signed in while the "which save to keep" screen was open, the choice and the save could reach the new account. Now `SaveAsync`, `ChooseSaveAsync` and `ResolveMergedSavesAsync` end with `context_changed` and nothing is saved, and the Steam Cloud screen is dropped: the copy waits for its own player.
- On Android, a key kept unsealed because the Android Keystore failed once stayed unsealed for good. Now every launch seals the same key again once the Keystore works, and the saved sign-in stays. Before Android 6.0 there is no Keystore and the key stays as it was.

## 1.0.5 - 2026-11-25

### Added
- Ready-made screens (`KrtuworksUnity.CreateUi()`, UI Toolkit, Unity 2022.3 and later): `await ui.EnsurePlayerAsync()` shows the age and terms screen before a new guest, a screen for players under 13 (the game goes on offline and the screen is not shown again until their 13th birthday), the screen for newer terms and an error screen with Try again and Keep playing. `ui.SignInAsync()` signs in the way the platform does: on a computer the system browser with a "Finish signing in in your browser" screen (Open the page again, Cancel), on iOS and Android the system's own sheet, on a console a code screen with the address, the QR of the complete address, a countdown and New code; backing out is a cancelled result, not an error. `ui.SaveAsync(slot, bytes, baseVersion, name)` shows both saves when another device saved first and does what the player picks (`DescribeSave` adds the game's own chapter, play time or picture to each card), and `ResolveMergedSavesAsync()` asks about the slots two merged accounts both hold. With Steam, a Steam Cloud copy that differs from the server's shows the two saves too (`PlatformSaveConflicts`). A guest gets the "link a Krtuworks ID" prompt in a corner when the SDK says it is time. `<KrtuworksSignInButton>` and `<KrtuworksAccountChip>` are a sign-in button and an account chip with its menu, for UXML or code. Every screen works with a gamepad and a keyboard, and consoles show the controller hints. Colours, corners and the backdrop are USS custom properties (`--kw-accent` ...) on `.kw-root` that a game's own style sheet overrides, every sentence can be replaced (`Texts`), and a game that draws its own screens implements `IUiHost` and gets the same models from `KrtuworksUi`. A WebGL build offers no sign-in (guests play).

### Fixed
- `KrtuworksUnity.SignInAsync` on a console tried to open the system browser, which consoles do not have. It now throws `NotSupportedException` that points to `StartDeviceLinkAsync` and the ready-made screens.
- An Xbox One build (`RuntimePlatform.XboxOne`) was reported as WINDOWS; it is now XBOX.

## 1.0.4 - 2026-11-22

### Fixed
- A late `account_merged` answer for a player who already left no longer signs out the player who plays now. Before, when a call made for one account was answered after the player had switched to another, the new player's tokens were dropped and the app was told of a merge that was not theirs. Now only the merged player is signed out; its queues still wait for the merge check.
- A session reports only its own time in use. Before, a session opened after another one (a new player, a session the server closed after 30 minutes) started from the whole launch's time, so its first heartbeat could claim an hour of play the session never had. `SESSION_MINUTES` in rich presence counts the session too.

## 1.0.3 - 2026-11-22

### Fixed
- A player's call is sent only with that player's token. Before, a call refused as expired while the player changed (a sign-in in another tab, a switch of accounts) could be sent again with the new player's token, and a queued save, stat, event or bug report could go out under whoever was signed in when it was sent. Now each call carries the player it was made for, and when the token in hand is another player's nothing is sent (`context_changed`); the work waits for its own player.
- Moving waiting progress to another account (the first sign-in after playing without one, a merge) adds nothing twice when it is cut short (the app closed between its two writes) and run again. The events queue move is safe the same way.
- One waiting save per slot: a newer save takes the place of an older one not sent yet (the older one's call ends with `save_replaced`), and the saves of a slot go in the order they were made, so an older copy never lands after a newer one. Before, every save made offline waited on its own and they went in no set order.

## 1.0.2 - 2026-11-15

### Changed
- No change in this package: the SDK packages share one version, and 1.0.2 fixes the Unreal plugins.

## 1.0.1 - 2026-11-15

### Fixed
- Player builds for every platform but iOS failed to compile (`UnityEngine.iOS` does not exist there); only the iOS player now marks the SDK's folder as not backed up.

## 1.0.0 - 2026-11-15

First release. Unity 2022.3 LTS or later.

### Added
- `KrtuworksUnity.InitializeAsync` with `Resources/krtuworks-config.json`; TEST in the Editor and development builds, LIVE in release builds; the app's type.
- Guests with a device key, Krtuworks ID sign-in on desktops (system browser, loopback return), phones (iOS ASWebAuthenticationSession, Android browser and the app's scheme) and consoles (a code to enter at id.krtuworks.com/link).
- Secrets in the platform's secure storage: Windows DPAPI, macOS Keychain, iOS Keychain (this device only), Android Keystore with a no-backup folder, Linux and Steam Deck sealed to the machine.
- Steam (Steamworks.NET adapter): the Steam account's player, each session's licence check, achievements both ways with the Steam accounts the player allowed: the session's Steam account (`PlatformLink`), `PlatformLinkNotice` for a second account waiting for the player's answer (`AnswerPlatformConsentAsync`), a third one or another Krtuworks ID's.
- Steam stats mirror the server (`IPlatformStats`): stats with a Steam API name get the server's value, never an increase; the launch's sync imports the player's existing Steam values where the stat's kind allows; values are stored on Steam at most every 2 minutes and on pause or exit. Only with the session's Steam account allowed; achievements unlock on Steam only then too.
- Steam Cloud mirrors the slots the console marks for it (`IPlatformCloud`; SAVE, PROFILE and SETTINGS, never DEVICE_SETTINGS): the server is the record and Steam holds each slot's current version as `krtuworks-<slot>.bin`; whichever side moved alone goes to the other; SETTINGS take the latest; a copy nothing can order waits for the player (`PlatformSaveConflict`, then `ResolveFileAsync`); a slot Steam has no room for is left alone. `SyncPlatformFilesAsync` lines them up on demand. Only with the session's Steam account allowed and Steam Cloud on.
- Leaderboards (the `leaderboards` module): `SubmitScoreAsync(key, value, details)` goes through the same durable progress queue as stats (frozen op id, resent unchanged after a lost answer, kept while the module is off); waiting scores fold once the board's rules are known (KEEP_BEST keeps the better, FORCE_UPDATE the last). `GetLeaderboardsAsync` (own score and rank) and `GetLeaderboardEntriesAsync` (global or around the player). With Steam (`IPlatformLeaderboards`) the player's own Steam row of a board that takes imports is brought in once per board and Steam account as a score; the SDK only reads Steam leaderboards, the server writes them.
- Steam rich presence (`IPlatformPresence`, games only): `SetPresenceAsync(key, parameters)` shows one of the states the app declares (read with an ETag and kept per player), filling LEVEL (the open attempt's level) and SESSION_MINUTES itself and writing them again at each level start and heartbeat; the result says why nothing was shown (`PresenceResult.Reason`) and it never throws for that. `ClearPresence`, `SetPresenceGroup(groupId, size)`, and the player's own switch `SetPresenceVisibleAsync` / `PresenceVisible` (hiding clears Steam at once and keeps the wanted state). Cleared when the player changes.
- DLC ownership: `Entitlements`, `RefreshEntitlementsAsync()` and `OwnsDlc(key)` (the DLC's product key). The server's answer for this launch comes first (its check of the session's Steam ticket); when the server could not check, the Steam client's own answer (`IPlatformOwnership`, Steamworks `SteamApps.BIsSubscribedApp` for the DLC's AppID); without that, the last server answer kept on the device per player and environment.
- Sessions, events, levels and deaths for games, stats and achievements kept on the device until the server has them, cloud saves with conflict handling, remote config, modules, A/B tests, player profile card.
- Bug reports with a screenshot (`CaptureScreenshotAsync`) and the "fixed" notice; profile picture reports.
- A guest's account deletion, its cancellation and data copy from inside the game.
- The validator (`KrtuworksUnity.ValidateAsync`) for the release report.
