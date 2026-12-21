package com.krtuworks.sdk.mobile;

import android.app.Activity;
import android.os.Bundle;
import android.util.DisplayMetrics;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.widget.FrameLayout;


import com.google.ads.mediation.admob.AdMobAdapter;
import com.google.android.gms.ads.AdError;
import com.google.android.gms.ads.AdListener;
import com.google.android.gms.ads.AdSize;
import com.google.android.gms.ads.AdView;
import com.google.android.gms.ads.appopen.AppOpenAd;
import com.google.android.gms.ads.AdRequest;
import com.google.android.gms.ads.FullScreenContentCallback;
import com.google.android.gms.ads.LoadAdError;
import com.google.android.gms.ads.MobileAds;
import com.google.android.gms.ads.interstitial.InterstitialAd;
import com.google.android.gms.ads.interstitial.InterstitialAdLoadCallback;
import com.google.android.gms.ads.rewarded.RewardedAd;
import com.google.android.gms.ads.rewarded.RewardedAdLoadCallback;
import com.google.android.gms.ads.rewarded.ServerSideVerificationOptions;
import com.google.android.ump.ConsentInformation;
import com.google.android.ump.ConsentRequestParameters;
import com.google.android.ump.UserMessagingPlatform;

import org.json.JSONObject;

import java.util.Map;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;

/**
 * Google Mobile Ads for the Krtuworks SDK: the user messaging platform's consent, interstitial, rewarded, app-open and banner
 * ads. Every method blocks the calling thread and answers JSON text; an ad that cannot be shown is a result, never an
 * exception. The caller resolves the ad unit of a placement.
 */
public final class KrtuworksAds {
    private static final long LOAD_SECONDS = 20;
    private static final long CONSENT_SECONDS = 180;
    /** A full-screen ad stays up as long as the player watches it. */
    private static final long SHOW_SECONDS = 600;

    private static final AtomicBoolean STARTED = new AtomicBoolean(false);

    private KrtuworksAds() {}

    private static String reply(boolean shown, String reason) {
        try {
            return new JSONObject().put("shown", shown).put("reason", reason).toString();
        } catch (Exception impossible) {
            return "{\"shown\":false,\"reason\":\"unknown\"}";
        }
    }

    private static String state(ConsentInformation info) {
        String name;
        switch (info.getConsentStatus()) {
            case ConsentInformation.ConsentStatus.REQUIRED:
                name = "required";
                break;
            case ConsentInformation.ConsentStatus.OBTAINED:
                name = "obtained";
                break;
            case ConsentInformation.ConsentStatus.NOT_REQUIRED:
                name = "not_required";
                break;
            default:
                name = "unknown";
                break;
        }
        try {
            return new JSONObject().put("state", name).toString();
        } catch (Exception impossible) {
            return "{\"state\":\"unknown\"}";
        }
    }

    /** The consent state without asking the player. */
    public static String consent() {
        return state(UserMessagingPlatform.getConsentInformation(KrtuActivity.get()));
    }

    /** Reads the consent state and shows the consent form when one is needed; answers the state afterwards. */
    public static String requestConsent() {
        final Activity activity = KrtuActivity.get();
        final ConsentInformation info = UserMessagingPlatform.getConsentInformation(activity);
        final CountDownLatch done = new CountDownLatch(1);
        activity.runOnUiThread(() -> info.requestConsentInfoUpdate(activity, new ConsentRequestParameters.Builder().build(),
                () -> UserMessagingPlatform.loadAndShowConsentFormIfRequired(activity, formError -> done.countDown()),
                updateError -> done.countDown()));
        try {
            done.await(CONSENT_SECONDS, TimeUnit.SECONDS);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
        }
        return state(info);
    }

    /** Whether the refreshed consent information says the game has to offer a privacy options entry. */
    public static String privacyOptionsRequired() {
        boolean required = UserMessagingPlatform.getConsentInformation(KrtuActivity.get()).getPrivacyOptionsRequirementStatus()
                == ConsentInformation.PrivacyOptionsRequirementStatus.REQUIRED;
        return value(required);
    }

    /** Shows the privacy options form and answers once the player closes it; true when it was shown. */
    public static String showPrivacyOptions() {
        final Activity activity = KrtuActivity.get();
        final CountDownLatch done = new CountDownLatch(1);
        final boolean[] shown = {false};
        activity.runOnUiThread(() -> UserMessagingPlatform.showPrivacyOptionsForm(activity, formError -> {
            shown[0] = formError == null;
            done.countDown();
        }));
        try {
            done.await(CONSENT_SECONDS, TimeUnit.SECONDS);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
        }
        return value(shown[0]);
    }

    private static String value(boolean flag) {
        try {
            return new JSONObject().put("value", flag).toString();
        } catch (Exception impossible) {
            return "{\"value\":false}";
        }
    }

    /** The request for one ad; `nonPersonalized` is "1" when the server allows only ads that are not personalized (AdMob's `npa=1`). */
    private static AdRequest requestFor(String nonPersonalized) {
        AdRequest.Builder builder = new AdRequest.Builder();
        if ("1".equals(nonPersonalized)) {
            Bundle extras = new Bundle();
            extras.putString("npa", "1");
            builder.addNetworkExtrasBundle(AdMobAdapter.class, extras);
        }
        return builder.build();
    }

    private static boolean start(Activity activity) {
        if (!UserMessagingPlatform.getConsentInformation(activity).canRequestAds()) return false;
        if (STARTED.compareAndSet(false, true)) MobileAds.initialize(activity.getApplicationContext());
        return true;
    }

    /** What a full-screen ad's show callbacks settle: shown once and then dismissed, or failed. */
    private static final class Outcome {
        final CountDownLatch done = new CountDownLatch(1);
        volatile boolean shown;
        volatile String reason = "";
    }

    private static FullScreenContentCallback callbackFor(final Outcome outcome) {
        return new FullScreenContentCallback() {
            @Override
            public void onAdShowedFullScreenContent() {
                outcome.shown = true;
            }

            @Override
            public void onAdFailedToShowFullScreenContent(AdError error) {
                outcome.reason = "show failed: " + error.getCode() + " " + error.getMessage();
                outcome.done.countDown();
            }

            @Override
            public void onAdDismissedFullScreenContent() {
                outcome.done.countDown();
            }
        };
    }

    public static String showInterstitial(final String unit, final String nonPersonalized) {
        final Activity activity = KrtuActivity.get();
        if (unit == null || unit.isEmpty()) return reply(false, "no ad unit");
        if (!start(activity)) return reply(false, "consent");
        final Outcome outcome = new Outcome();
        final CountDownLatch loaded = new CountDownLatch(1);
        final InterstitialAd[] ad = new InterstitialAd[1];
        activity.runOnUiThread(() -> InterstitialAd.load(activity, unit, requestFor(nonPersonalized), new InterstitialAdLoadCallback() {
            @Override
            public void onAdLoaded(InterstitialAd loadedAd) {
                ad[0] = loadedAd;
                loaded.countDown();
            }

            @Override
            public void onAdFailedToLoad(LoadAdError error) {
                outcome.reason = "load failed: " + error.getCode() + " " + error.getMessage();
                loaded.countDown();
            }
        }));
        try {
            loaded.await(LOAD_SECONDS, TimeUnit.SECONDS);
            if (ad[0] == null) return reply(false, outcome.reason.isEmpty() ? "no fill in time" : outcome.reason);
            ad[0].setFullScreenContentCallback(callbackFor(outcome));
            activity.runOnUiThread(() -> ad[0].show(activity));
            outcome.done.await(SHOW_SECONDS, TimeUnit.SECONDS);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return reply(false, "interrupted");
        }
        return reply(outcome.shown, outcome.reason);
    }

    /** `customData` and `userId` go to the server-side verification options unchanged; `nonPersonalized` is as for the interstitial. */
    public static String showRewarded(final String unit, final String customData, final String userId, final String nonPersonalized) {
        final Activity activity = KrtuActivity.get();
        if (unit == null || unit.isEmpty()) return reply(false, "no ad unit");
        if (!start(activity)) return reply(false, "consent");
        final Outcome outcome = new Outcome();
        final CountDownLatch loaded = new CountDownLatch(1);
        final RewardedAd[] ad = new RewardedAd[1];
        activity.runOnUiThread(() -> RewardedAd.load(activity, unit, requestFor(nonPersonalized), new RewardedAdLoadCallback() {
            @Override
            public void onAdLoaded(RewardedAd loadedAd) {
                ad[0] = loadedAd;
                loaded.countDown();
            }

            @Override
            public void onAdFailedToLoad(LoadAdError error) {
                outcome.reason = "load failed: " + error.getCode() + " " + error.getMessage();
                loaded.countDown();
            }
        }));
        try {
            loaded.await(LOAD_SECONDS, TimeUnit.SECONDS);
            if (ad[0] == null) return reply(false, outcome.reason.isEmpty() ? "no fill in time" : outcome.reason);
            ad[0].setServerSideVerificationOptions(new ServerSideVerificationOptions.Builder().setUserId(userId).setCustomData(customData).build());
            ad[0].setFullScreenContentCallback(callbackFor(outcome));
            activity.runOnUiThread(() -> ad[0].show(activity, reward -> { }));
            outcome.done.await(SHOW_SECONDS, TimeUnit.SECONDS);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return reply(false, "interrupted");
        }
        return reply(outcome.shown, outcome.reason);
    }

    /** App-open ad: loaded and shown like an interstitial; `unit` is the unit the server named for the session's platform. */
    public static String showAppOpen(final String unit, final String nonPersonalized) {
        final Activity activity = KrtuActivity.get();
        if (unit == null || unit.isEmpty()) return reply(false, "no ad unit");
        if (!start(activity)) return reply(false, "consent");
        final Outcome outcome = new Outcome();
        final CountDownLatch loaded = new CountDownLatch(1);
        final AppOpenAd[] ad = new AppOpenAd[1];
        activity.runOnUiThread(() -> AppOpenAd.load(activity, unit, requestFor(nonPersonalized), new AppOpenAd.AppOpenAdLoadCallback() {
            @Override
            public void onAdLoaded(AppOpenAd loadedAd) {
                ad[0] = loadedAd;
                loaded.countDown();
            }

            @Override
            public void onAdFailedToLoad(LoadAdError error) {
                outcome.reason = "load failed: " + error.getCode() + " " + error.getMessage();
                loaded.countDown();
            }
        }));
        try {
            loaded.await(LOAD_SECONDS, TimeUnit.SECONDS);
            if (ad[0] == null) return reply(false, outcome.reason.isEmpty() ? "no fill in time" : outcome.reason);
            ad[0].setFullScreenContentCallback(callbackFor(outcome));
            activity.runOnUiThread(() -> ad[0].show(activity));
            outcome.done.await(SHOW_SECONDS, TimeUnit.SECONDS);
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return reply(false, "interrupted");
        }
        return reply(outcome.shown, outcome.reason);
    }

    /** One banner per placement: the view, where it sits, and the impressions the network counted since they were last taken. */
    private static final class Banner {
        AdView view;
        String unit;
        String position;
        String nonPersonalized;
        /** Whether the game hid the banner: a view made again for a new screen size keeps it. */
        boolean hidden;
        final AtomicInteger impressions = new AtomicInteger();
    }

    private static final Map<String, Banner> BANNERS = new ConcurrentHashMap<>();

    private static int screenWidthDp(Activity activity) {
        DisplayMetrics metrics = activity.getResources().getDisplayMetrics();
        return (int) (metrics.widthPixels / metrics.density);
    }

    /** Runs a banner call on the UI thread; a failure there leaves the banner as it was and never reaches the game's activity. */
    private static void onUi(Activity activity, Runnable work) {
        activity.runOnUiThread(() -> {
            try {
                work.run();
            } catch (RuntimeException failed) {
                // The banner stays as it was.
            }
        });
    }

    /** Builds and loads the placement's banner view on the UI thread and attaches it to the top or bottom edge of the activity's content. */
    private static void attach(final Activity activity, final Banner banner, final CountDownLatch loaded, final String[] failure) {
        AdView view = new AdView(activity);
        view.setAdUnitId(banner.unit);
        view.setAdSize(AdSize.getCurrentOrientationAnchoredAdaptiveBannerAdSize(activity, screenWidthDp(activity)));
        view.setAdListener(new AdListener() {
            @Override
            public void onAdLoaded() {
                loaded.countDown();
            }

            @Override
            public void onAdFailedToLoad(LoadAdError error) {
                failure[0] = "load failed: " + error.getCode() + " " + error.getMessage();
                loaded.countDown();
            }

            @Override
            public void onAdImpression() {
                banner.impressions.incrementAndGet();
            }
        });
        view.setVisibility(banner.hidden ? View.GONE : View.VISIBLE);
        FrameLayout.LayoutParams params = new FrameLayout.LayoutParams(FrameLayout.LayoutParams.WRAP_CONTENT, FrameLayout.LayoutParams.WRAP_CONTENT,
                "top".equals(banner.position) ? Gravity.TOP | Gravity.CENTER_HORIZONTAL : Gravity.BOTTOM | Gravity.CENTER_HORIZONTAL);
        ((ViewGroup) activity.findViewById(android.R.id.content)).addView(view, params);
        banner.view = view;
        view.loadAd(requestFor(banner.nonPersonalized));
    }

    private static void removeView(Banner banner) {
        if (banner == null || banner.view == null) return;
        banner.view.destroy();
        ViewGroup parent = (ViewGroup) banner.view.getParent();
        if (parent != null) parent.removeView(banner.view);
        banner.view = null;
    }

    /** Creates and shows the placement's banner (replacing one of the same placement); answers once the first ad has loaded or failed. */
    public static String showBanner(final String placement, final String unit, final String position, final String nonPersonalized) {
        final Activity activity = KrtuActivity.get();
        if (unit == null || unit.isEmpty()) return reply(false, "no ad unit");
        if (!start(activity)) return reply(false, "consent");
        final Banner banner = new Banner();
        banner.unit = unit;
        banner.position = position;
        banner.nonPersonalized = nonPersonalized;
        final CountDownLatch loaded = new CountDownLatch(1);
        final String[] failure = {""};
        activity.runOnUiThread(() -> {
            try {
                Banner old = BANNERS.put(placement, banner);
                if (old != null) {
                    // The replaced banner's counted impressions are still owed to the player's report.
                    banner.impressions.addAndGet(old.impressions.getAndSet(0));
                    removeView(old);
                }
                attach(activity, banner, loaded, failure);
            } catch (RuntimeException failed) {
                failure[0] = "banner failed: " + failed;
                loaded.countDown();
            }
        });
        try {
            boolean answered = loaded.await(LOAD_SECONDS, TimeUnit.SECONDS);
            if (!answered || !failure[0].isEmpty()) {
                // Only this call's own banner is removed: a newer call for the placement has replaced it by now and keeps its own.
                onUi(activity, () -> {
                    if (BANNERS.remove(placement, banner)) removeView(banner);
                });
                return reply(false, answered ? failure[0] : "no fill in time");
            }
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return reply(false, "interrupted");
        }
        return reply(true, "");
    }

    /** Hides the placement's banner without destroying it. */
    public static String hideBanner(final String placement) {
        final Banner banner = BANNERS.get(placement);
        if (banner == null || banner.view == null) return value(false);
        onUi(KrtuActivity.get(), () -> {
            banner.hidden = true;
            if (banner.view != null) banner.view.setVisibility(View.GONE);
        });
        return value(true);
    }

    /** Removes the placement's banner; its impressions stay to be taken. */
    public static String destroyBanner(final String placement) {
        final Banner banner = BANNERS.get(placement);
        if (banner == null) return value(false);
        onUi(KrtuActivity.get(), () -> removeView(banner));
        return value(true);
    }

    /**
     * The screen size changed: every banner gets a new adaptive size and a new request, in the place it was. A view takes its size once,
     * so each is replaced by a new view; the banner's impressions and whether it is hidden carry over.
     */
    public static String relayoutBanners() {
        final Activity activity = KrtuActivity.get();
        onUi(activity, () -> {
            for (Banner banner : BANNERS.values()) {
                if (banner.view == null) continue;
                try {
                    removeView(banner);
                    attach(activity, banner, new CountDownLatch(1), new String[1]);
                } catch (RuntimeException failed) {
                    // This banner is gone; the others are still laid out.
                    removeView(banner);
                }
            }
        });
        return value(true);
    }

    /** The impressions the network counted for the placement's banner since the last call. */
    public static String takeBannerImpressions(final String placement) {
        Banner banner = BANNERS.get(placement);
        int taken = banner == null ? 0 : banner.impressions.getAndSet(0);
        try {
            return new JSONObject().put("value", taken).toString();
        } catch (Exception impossible) {
            return "{\"value\":0}";
        }
    }
}
