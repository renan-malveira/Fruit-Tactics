// App Tracking Transparency bridge for Fruit Tactics.
// C# side: Assets/Scripts/Core/Privacy/TrackingAuthorization.cs
// The AppTrackingTransparency framework is linked by StoreReleaseSetup (iOS post-process).

#import <Foundation/Foundation.h>
#import <AppTrackingTransparency/AppTrackingTransparency.h>

typedef void (*FTTrackingCallback)(int status);

extern "C" {

int FT_GetTrackingAuthorizationStatus()
{
    if (@available(iOS 14, *)) {
        return (int)[ATTrackingManager trackingAuthorizationStatus];
    }
    return 3; // authorized: ATT does not exist before iOS 14
}

void FT_RequestTrackingAuthorization(FTTrackingCallback callback)
{
    if (@available(iOS 14, *)) {
        [ATTrackingManager requestTrackingAuthorizationWithCompletionHandler:^(ATTrackingManagerAuthorizationStatus status) {
            dispatch_async(dispatch_get_main_queue(), ^{
                if (callback != NULL) callback((int)status);
            });
        }];
        return;
    }

    if (callback != NULL) callback(3);
}

// Reads a value the Google consent form (UMP) saved in NSUserDefaults, such as
// IABTCF_gdprApplies or IABTCF_PurposeConsents. Returns NULL if it is not set.
// The string is malloc'd: the C# marshaller frees it.
char* FT_CopyUserDefaultsString(const char* key)
{
    if (key == NULL) return NULL;

    id value = [[NSUserDefaults standardUserDefaults] objectForKey:[NSString stringWithUTF8String:key]];
    NSString* text = nil;
    if ([value isKindOfClass:[NSString class]]) text = (NSString*)value;
    else if ([value isKindOfClass:[NSNumber class]]) text = [(NSNumber*)value stringValue];

    if (text == nil) return NULL;
    return strdup([text UTF8String]);
}

}
