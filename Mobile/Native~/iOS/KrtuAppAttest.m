// App Attest for the Krtuworks SDK: the device key this install proves with, its one attestation and its assertions. The key id
// is kept in the app's defaults; an assertion the service refuses for the key drops it, so the next proof attests a new key.
// `KrtuAppAttestCall` answers every request once, through `reply`, with JSON text; the client data hash arrives in base64.
#import <DeviceCheck/DeviceCheck.h>
#import <Foundation/Foundation.h>

typedef void (*KrtuReply)(int request, const char* json);

static NSString* const KrtuAppAttestKey = @"krtu.appAttest.keyId";

static void KrtuAttestAnswer(KrtuReply reply, int request, NSDictionary* value)
{
    NSData* data = [NSJSONSerialization dataWithJSONObject:value options:0 error:nil];
    NSString* text = data == nil ? @"{}" : [[NSString alloc] initWithData:data encoding:NSUTF8StringEncoding];
    reply(request, [text UTF8String]);
}

static NSDictionary* KrtuAttestUnavailable(void)
{
    return @{@"error": @"licence_proof_unavailable"};
}

void KrtuAppAttestCall(const char* method, const char* argsJson, int request, KrtuReply reply)
{
    NSString* name = [NSString stringWithUTF8String:method];
    NSArray* args = [NSJSONSerialization JSONObjectWithData:[[NSString stringWithUTF8String:argsJson] dataUsingEncoding:NSUTF8StringEncoding] options:0 error:nil];
    DCAppAttestService* service = DCAppAttestService.sharedService;
    if ([name isEqualToString:@"keyId"])
    {
        NSString* keyId = [NSUserDefaults.standardUserDefaults stringForKey:KrtuAppAttestKey];
        KrtuAttestAnswer(reply, request, keyId == nil ? @{} : @{@"keyId": keyId});
        return;
    }
    if (!service.isSupported || ![args isKindOfClass:NSArray.class])
    {
        KrtuAttestAnswer(reply, request, KrtuAttestUnavailable());
        return;
    }
    if ([name isEqualToString:@"attest"] && args.count == 1)
    {
        NSData* hash = [[NSData alloc] initWithBase64EncodedString:args[0] options:0];
        [service generateKeyWithCompletionHandler:^(NSString* keyId, NSError* error) {
            if (error != nil || keyId == nil || hash == nil)
            {
                KrtuAttestAnswer(reply, request, KrtuAttestUnavailable());
                return;
            }
            [service attestKey:keyId clientDataHash:hash completionHandler:^(NSData* attestation, NSError* attestError) {
                if (attestError != nil || attestation == nil)
                {
                    KrtuAttestAnswer(reply, request, KrtuAttestUnavailable());
                    return;
                }
                [NSUserDefaults.standardUserDefaults setObject:keyId forKey:KrtuAppAttestKey];
                KrtuAttestAnswer(reply, request, @{@"keyId": keyId, @"attestation": [attestation base64EncodedStringWithOptions:0]});
            }];
        }];
        return;
    }
    if ([name isEqualToString:@"assert"] && args.count == 2)
    {
        NSString* keyId = args[0];
        NSData* hash = [[NSData alloc] initWithBase64EncodedString:args[1] options:0];
        if (hash == nil)
        {
            KrtuAttestAnswer(reply, request, KrtuAttestUnavailable());
            return;
        }
        [service generateAssertion:keyId clientDataHash:hash completionHandler:^(NSData* assertion, NSError* error) {
            if (error != nil || assertion == nil)
            {
                if (error.code == DCErrorInvalidKey) [NSUserDefaults.standardUserDefaults removeObjectForKey:KrtuAppAttestKey];
                KrtuAttestAnswer(reply, request, KrtuAttestUnavailable());
                return;
            }
            KrtuAttestAnswer(reply, request, @{@"assertion": [assertion base64EncodedStringWithOptions:0]});
        }];
        return;
    }
    KrtuAttestAnswer(reply, request, @{@"error": @"bridge_failed"});
}
