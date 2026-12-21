// Game Center for the Krtuworks SDK: the signed proof of the local player (GameKit's identity verification signature).
// GameKit signs the player in at launch through the authenticate handler; `KrtuGameCenterCall` answers every request once,
// through `reply`, with JSON text. An identity proof asked before the handler has answered for the first time is answered
// `{"pending": true}` at once (nothing here waits): the caller asks again.
#import <Foundation/Foundation.h>
#import <GameKit/GameKit.h>
#import <UIKit/UIKit.h>
#import <stdatomic.h>

typedef void (*KrtuReply)(int request, const char* json);

/** Set once GameKit has called the authenticate handler for the first time: it signed the player in, or showed the sign-in sheet, or failed. */
static _Atomic(BOOL) KrtuAuthenticateAnswered = NO;

static NSString* KrtuJson(NSDictionary* value)
{
    NSData* data = [NSJSONSerialization dataWithJSONObject:value options:0 error:nil];
    return data == nil ? @"{}" : [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
}

static void KrtuAnswer(KrtuReply reply, int request, NSDictionary* value)
{
    reply(request, [KrtuJson(value) UTF8String]);
}

/** The top view controller, for the sign-in sheet GameKit hands over. Main thread only. */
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

void KrtuGameCenterCall(const char* method, const char* argsJson, int request, KrtuReply reply)
{
    NSString* name = [NSString stringWithUTF8String:method];
    if ([name isEqualToString:@"start"])
    {
        dispatch_async(dispatch_get_main_queue(), ^{
            GKLocalPlayer.localPlayer.authenticateHandler = ^(UIViewController* controller, NSError* error) {
                atomic_store(&KrtuAuthenticateAnswered, YES);
                if (controller != nil) [KrtuTopController() presentViewController:controller animated:YES completion:nil];
            };
            KrtuAnswer(reply, request, @{});
        });
        return;
    }
    if (![name isEqualToString:@"identityProof"])
    {
        KrtuAnswer(reply, request, @{@"error": @"bridge_failed"});
        return;
    }
    GKLocalPlayer* player = GKLocalPlayer.localPlayer;
    if (!player.isAuthenticated)
    {
        KrtuAnswer(reply, request, atomic_load(&KrtuAuthenticateAnswered) ? @{} : @{@"pending": @YES});
        return;
    }
    [player fetchItemsForIdentityVerificationSignature:^(NSURL* publicKeyUrl, NSData* signature, NSData* salt, uint64_t timestamp, NSError* error) {
        if (error != nil || publicKeyUrl == nil || signature == nil || salt == nil)
        {
            KrtuAnswer(reply, request, @{});
            return;
        }
        KrtuAnswer(reply, request, @{@"gameCenter": @{
            @"playerIdKind": @"TEAM",
            @"playerId": player.teamPlayerID ?: @"",
            @"teamPlayerId": player.teamPlayerID ?: @"",
            @"gamePlayerId": player.gamePlayerID ?: @"",
            @"bundleId": NSBundle.mainBundle.bundleIdentifier ?: @"",
            @"publicKeyUrl": publicKeyUrl.absoluteString ?: @"",
            @"signature": [signature base64EncodedStringWithOptions:0],
            @"salt": [salt base64EncodedStringWithOptions:0],
            @"timestamp": @(timestamp),
        }});
    }];
}
