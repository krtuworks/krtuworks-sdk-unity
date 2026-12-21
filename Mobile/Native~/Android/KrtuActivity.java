package com.krtuworks.sdk.mobile;

import android.app.Activity;

import com.unity3d.player.UnityPlayer;

/** The running activity of the game, as Unity names it. The helpers of this package ask for it here and know no engine. */
final class KrtuActivity {
    private KrtuActivity() {}

    static Activity get() {
        return UnityPlayer.currentActivity;
    }
}
