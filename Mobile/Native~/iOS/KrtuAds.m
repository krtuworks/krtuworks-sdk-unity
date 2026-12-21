// Google Mobile Ads for the Krtuworks SDK, with the user messaging platform's consent. `KrtuAdsCall` answers every request
// once, through `reply`, with JSON text; an ad that cannot be shown is a result, never an error. The caller resolves the ad
// unit of a placement.
#import <Foundation/Foundation.h>
#import <GoogleMobileAds/GoogleMobileAds.h>
#import <UIKit/UIKit.h>
#import <UserMessagingPlatform/UserMessagingPlatform.h>

typedef void (*KrtuReply)(int request, const char* json);

static NSString* KrtuJson(NSDictionary* value)
{
    NSData* data = [NSJSONSerialization dataWithJSONObject:value options:0 error:nil];
    return data == nil ? @"{}" : [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
}

static void KrtuAnswer(KrtuReply reply, int request, NSDictionary* value)
{
    reply(request, [KrtuJson(value) UTF8String]);
}

static void KrtuAnswerAd(KrtuReply reply, int request, BOOL shown, NSString* reason)
{
    KrtuAnswer(reply, request, @{@"shown": @(shown), @"reason": reason ?: @""});
}

static UIViewController* KrtuTopController(void)
{
    UIWindow* window = nil;
    for (UIScene* scene in UIApplication.sharedApplication.connectedScenes)
    {
        if ([scene isKindOfClass:UIWindowScene.class] && scene.activationState == UISceneActivationStateForegroundActive)
        {
            for (UIWindow* candidate in ((UIWindowScene*)scene).windows)
            {
                if (candidate.isKeyWindow) window = candidate;
            }
        }
    }
    UIViewController* top = window.rootViewController;
    while (top.presentedViewController != nil) top = top.presentedViewController;
    return top;
}

static NSString* KrtuConsentName(UMPConsentStatus status)
{
    switch (status)
    {
        case UMPConsentStatusRequired: return @"required";
        case UMPConsentStatusObtained: return @"obtained";
        case UMPConsentStatusNotRequired: return @"not_required";
        default: return @"unknown";
    }
}

/** The delegates of the ads on screen: an ad holds its delegate only weakly. */
static NSMutableSet* KrtuLiveDelegates(void)
{
    static NSMutableSet* live;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ live = [NSMutableSet set]; });
    return live;
}

/** A full-screen ad's delegate: settles the request once, when the ad closes or fails to show. */
@interface KrtuAdDelegate : NSObject <GADFullScreenContentDelegate>
@property(nonatomic) KrtuReply Reply;
@property(nonatomic) int Request;
@property(nonatomic) BOOL Shown;
@property(nonatomic) BOOL Settled;
/** Held until the ad closes: nothing else keeps it alive while it is on screen. */
@property(nonatomic) id Ad;
@end

@implementation KrtuAdDelegate
- (void)adWillPresentFullScreenContent:(id<GADFullScreenPresentingAd>)ad
{
    self.Shown = YES;
}
- (void)settle:(NSString*)reason
{
    if (self.Settled) return;
    self.Settled = YES;
    [KrtuLiveDelegates() removeObject:self];
    KrtuAnswerAd(self.Reply, self.Request, self.Shown, reason);
}
- (void)ad:(id<GADFullScreenPresentingAd>)ad didFailToPresentFullScreenContentWithError:(NSError*)error
{
    [self settle:[@"show failed: " stringByAppendingString:error.localizedDescription]];
}
- (void)adDidDismissFullScreenContent:(id<GADFullScreenPresentingAd>)ad
{
    [self settle:@""];
}
@end

/** The request for one ad; `nonPersonalized` is "1" when the server allows only ads that are not personalized (AdMob's `npa=1`). */
static GADRequest* KrtuRequest(NSString* nonPersonalized)
{
    GADRequest* request = [GADRequest request];
    if ([nonPersonalized isEqualToString:@"1"])
    {
        GADExtras* extras = [[GADExtras alloc] init];
        extras.additionalParameters = @{@"npa": @"1"};
        [request registerAdNetworkExtras:extras];
    }
    return request;
}

/** The network starts once, after the player's consent allows ad requests. */
static BOOL KrtuStart(void)
{
    if (!UMPConsentInformation.sharedInstance.canRequestAds) return NO;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ [GADMobileAds.sharedInstance startWithCompletionHandler:nil]; });
    return YES;
}

/** A placement's banner: the view, its place, and the impressions the network counted since they were last taken. */
@interface KrtuBanner : NSObject <GADBannerViewDelegate>
@property(nonatomic, strong) GADBannerView* View;
@property(nonatomic, copy) NSString* Placement;
@property(nonatomic, copy) NSString* Position;
@property(nonatomic, copy) NSString* NonPersonalized;
@property(nonatomic) NSInteger Impressions;
@property(nonatomic) KrtuReply Reply;
@property(nonatomic) int Request;
@property(nonatomic) BOOL Settled;
@end

static NSMutableDictionary<NSString*, KrtuBanner*>* KrtuBanners(void)
{
    static NSMutableDictionary* banners;
    static dispatch_once_t once;
    dispatch_once(&once, ^{ banners = [NSMutableDictionary dictionary]; });
    return banners;
}

/** An anchored adaptive banner as wide as the safe area of the screen. */
static GADAdSize KrtuBannerSize(void)
{
    UIView* root = KrtuTopController().view;
    CGFloat width = CGRectGetWidth(UIEdgeInsetsInsetRect(root.bounds, root.safeAreaInsets));
    return GADCurrentOrientationAnchoredAdaptiveBannerAdSizeWithWidth(width);
}

static void KrtuPlaceBanner(KrtuBanner* banner)
{
    UIView* root = KrtuTopController().view;
    banner.View.translatesAutoresizingMaskIntoConstraints = NO;
    if (banner.View.superview == nil) [root addSubview:banner.View];
    [banner.View.centerXAnchor constraintEqualToAnchor:root.centerXAnchor].active = YES;
    if ([banner.Position isEqualToString:@"top"]) [banner.View.topAnchor constraintEqualToAnchor:root.safeAreaLayoutGuide.topAnchor].active = YES;
    else [banner.View.bottomAnchor constraintEqualToAnchor:root.safeAreaLayoutGuide.bottomAnchor].active = YES;
}

static void KrtuRemoveBanner(KrtuBanner* banner)
{
    [banner.View removeFromSuperview];
    banner.View.delegate = nil;
}

/** Takes the banner off the screen and out of the registry, unless a newer call for its placement has replaced it there. */
static void KrtuDropBanner(KrtuBanner* banner)
{
    KrtuRemoveBanner(banner);
    if (KrtuBanners()[banner.Placement] == banner) [KrtuBanners() removeObjectForKey:banner.Placement];
}

@implementation KrtuBanner
- (void)settle:(NSString*)reason
{
    if (self.Settled) return;
    self.Settled = YES;
    KrtuAnswerAd(self.Reply, self.Request, reason.length == 0, reason);
}
- (void)bannerViewDidReceiveAd:(GADBannerView*)bannerView
{
    [self settle:@""];
}
- (void)bannerView:(GADBannerView*)bannerView didFailToReceiveAdWithError:(NSError*)error
{
    // A banner that never loaded is dropped with its entry; one that failed to refresh stays where it is.
    BOOL firstLoad = !self.Settled;
    [self settle:[@"load failed: " stringByAppendingString:error.localizedDescription]];
    if (firstLoad) KrtuDropBanner(self);
}
- (void)bannerViewDidRecordImpression:(GADBannerView*)bannerView
{
    self.Impressions += 1;
}
@end

/** The banner calls: every one answers once through `reply`; the view work is on the main queue. */
static BOOL KrtuBannerCall(NSString* name, NSString* (^arg)(NSUInteger), int request, KrtuReply reply)
{
    if ([name isEqualToString:@"showBanner"])
    {
        NSString* placement = arg(0);
        NSString* unit = arg(1);
        if (unit.length == 0) { KrtuAnswerAd(reply, request, NO, @"no ad unit"); return YES; }
        if (!KrtuStart()) { KrtuAnswerAd(reply, request, NO, @"consent"); return YES; }
        dispatch_async(dispatch_get_main_queue(), ^{
            KrtuBanner* old = KrtuBanners()[placement];
            KrtuBanner* banner = [[KrtuBanner alloc] init];
            if (old != nil)
            {
                // The replaced banner's counted impressions are still owed to the player's report.
                banner.Impressions = old.Impressions;
                KrtuRemoveBanner(old);
            }
            banner.Placement = placement;
            banner.Position = arg(2);
            banner.NonPersonalized = arg(3);
            banner.Reply = reply;
            banner.Request = request;
            banner.View = [[GADBannerView alloc] initWithAdSize:KrtuBannerSize()];
            banner.View.adUnitID = unit;
            banner.View.rootViewController = KrtuTopController();
            banner.View.delegate = banner;
            KrtuBanners()[placement] = banner;
            KrtuPlaceBanner(banner);
            [banner.View loadRequest:KrtuRequest(banner.NonPersonalized)];
            dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 20 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
                if (banner.Settled) return;
                [banner settle:@"no fill in time"];
                KrtuDropBanner(banner);
            });
        });
        return YES;
    }
    if ([name isEqualToString:@"hideBanner"] || [name isEqualToString:@"destroyBanner"])
    {
        NSString* placement = arg(0);
        BOOL destroy = [name isEqualToString:@"destroyBanner"];
        dispatch_async(dispatch_get_main_queue(), ^{
            KrtuBanner* banner = KrtuBanners()[placement];
            if (banner == nil) { KrtuAnswer(reply, request, @{@"value": @NO}); return; }
            if (destroy) KrtuRemoveBanner(banner); else banner.View.hidden = YES;
            KrtuAnswer(reply, request, @{@"value": @YES});
        });
        return YES;
    }
    if ([name isEqualToString:@"relayoutBanners"])
    {
        dispatch_async(dispatch_get_main_queue(), ^{
            for (KrtuBanner* banner in KrtuBanners().allValues)
            {
                if (banner.View.superview == nil) continue;
                banner.View.adSize = KrtuBannerSize();
                [banner.View loadRequest:KrtuRequest(banner.NonPersonalized)];
            }
            KrtuAnswer(reply, request, @{@"value": @YES});
        });
        return YES;
    }
    if ([name isEqualToString:@"takeBannerImpressions"])
    {
        dispatch_async(dispatch_get_main_queue(), ^{
            KrtuBanner* banner = KrtuBanners()[arg(0)];
            NSInteger taken = banner == nil ? 0 : banner.Impressions;
            if (banner != nil) banner.Impressions = 0;
            KrtuAnswer(reply, request, @{@"value": @(taken)});
        });
        return YES;
    }
    return NO;
}

void KrtuAdsCall(const char* method, const char* argsJson, int request, KrtuReply reply)
{
    NSString* name = [NSString stringWithUTF8String:method];
    NSData* argsData = [[NSString stringWithUTF8String:argsJson] dataUsingEncoding:NSUTF8StringEncoding];
    NSArray* args = [NSJSONSerialization JSONObjectWithData:argsData options:0 error:nil];
    if (![args isKindOfClass:NSArray.class]) args = @[];
    NSString* (^arg)(NSUInteger) = ^NSString*(NSUInteger index) { return index < args.count ? args[index] : @""; };

    if ([name isEqualToString:@"consent"])
    {
        KrtuAnswer(reply, request, @{@"state": KrtuConsentName(UMPConsentInformation.sharedInstance.consentStatus)});
        return;
    }
    if ([name isEqualToString:@"requestConsent"])
    {
        dispatch_async(dispatch_get_main_queue(), ^{
            [UMPConsentInformation.sharedInstance requestConsentInfoUpdateWithParameters:[[UMPRequestParameters alloc] init]
                completionHandler:^(NSError* updateError) {
                    [UMPConsentForm loadAndPresentIfRequiredFromViewController:KrtuTopController() completionHandler:^(NSError* formError) {
                        KrtuAnswer(reply, request, @{@"state": KrtuConsentName(UMPConsentInformation.sharedInstance.consentStatus)});
                    }];
                }];
        });
        return;
    }
    if ([name isEqualToString:@"privacyOptionsRequired"])
    {
        KrtuAnswer(reply, request, @{@"value": @(UMPConsentInformation.sharedInstance.privacyOptionsRequirementStatus == UMPPrivacyOptionsRequirementStatusRequired)});
        return;
    }
    if ([name isEqualToString:@"showPrivacyOptions"])
    {
        dispatch_async(dispatch_get_main_queue(), ^{
            [UMPConsentForm presentPrivacyOptionsFormFromViewController:KrtuTopController() completionHandler:^(NSError* formError) {
                KrtuAnswer(reply, request, @{@"value": @(formError == nil)});
            }];
        });
        return;
    }
    if (KrtuBannerCall(name, arg, request, reply)) return;
    BOOL interstitial = [name isEqualToString:@"showInterstitial"];
    BOOL appOpen = [name isEqualToString:@"showAppOpen"];
    BOOL rewarded = [name isEqualToString:@"showRewarded"];
    if (!interstitial && !rewarded && !appOpen)
    {
        KrtuAnswer(reply, request, @{@"error": @"bridge_failed"});
        return;
    }
    NSString* unit = arg(0);
    // The flag is the last argument: the interstitial and the app-open ad take (unit, flag), the rewarded ad (unit, customData, userId, flag).
    NSString* nonPersonalized = rewarded ? arg(3) : arg(1);
    if (unit.length == 0)
    {
        KrtuAnswerAd(reply, request, NO, @"no ad unit");
        return;
    }
    if (!KrtuStart())
    {
        KrtuAnswerAd(reply, request, NO, @"consent");
        return;
    }
    // A load that never answers must not leave the request open: a quiet network answers within seconds.
    __block BOOL loadSettled = NO;
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 20 * NSEC_PER_SEC), dispatch_get_main_queue(), ^{
        if (loadSettled) return;
        loadSettled = YES;
        KrtuAnswerAd(reply, request, NO, @"no fill in time");
    });
    dispatch_async(dispatch_get_main_queue(), ^{
        void (^present)(id, NSString*) = ^(id ad, NSString* loadFailure) {
            if (loadSettled) return;
            loadSettled = YES;
            if (ad == nil)
            {
                KrtuAnswerAd(reply, request, NO, loadFailure.length > 0 ? loadFailure : @"no fill in time");
                return;
            }
            KrtuAdDelegate* delegate = [[KrtuAdDelegate alloc] init];
            delegate.Reply = reply;
            delegate.Request = request;
            delegate.Ad = ad;
            [KrtuLiveDelegates() addObject:delegate];
            ((id<GADFullScreenPresentingAd>)ad).fullScreenContentDelegate = delegate;
            if (interstitial)
            {
                [(GADInterstitialAd*)ad presentFromRootViewController:KrtuTopController()];
            }
            else if (appOpen)
            {
                [(GADAppOpenAd*)ad presentFromRootViewController:KrtuTopController()];
            }
            else
            {
                GADServerSideVerificationOptions* options = [[GADServerSideVerificationOptions alloc] init];
                options.customRewardString = arg(1);
                options.userIdentifier = arg(2);
                ((GADRewardedAd*)ad).serverSideVerificationOptions = options;
                [(GADRewardedAd*)ad presentFromRootViewController:KrtuTopController() userDidEarnRewardHandler:^{}];
            }
        };
        if (interstitial)
        {
            [GADInterstitialAd loadWithAdUnitID:unit request:KrtuRequest(nonPersonalized) completionHandler:^(GADInterstitialAd* ad, NSError* error) {
                present(ad, error == nil ? @"" : [@"load failed: " stringByAppendingString:error.localizedDescription]);
            }];
        }
        else if (appOpen)
        {
            [GADAppOpenAd loadWithAdUnitID:unit request:KrtuRequest(nonPersonalized) completionHandler:^(GADAppOpenAd* ad, NSError* error) {
                present(ad, error == nil ? @"" : [@"load failed: " stringByAppendingString:error.localizedDescription]);
            }];
        }
        else
        {
            [GADRewardedAd loadWithAdUnitID:unit request:KrtuRequest(nonPersonalized) completionHandler:^(GADRewardedAd* ad, NSError* error) {
                present(ad, error == nil ? @"" : [@"load failed: " stringByAppendingString:error.localizedDescription]);
            }];
        }
    });
}
