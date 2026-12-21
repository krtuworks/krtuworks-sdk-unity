package com.krtuworks.sdk.mobile;

import com.google.android.gms.games.GamesSignInClient;
import com.google.android.gms.games.PlayGames;
import com.google.android.gms.games.PlayGamesSdk;

import org.json.JSONObject;

import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;

/**
 * Play Games services (v2) for the Krtuworks SDK: the player's one-time server auth code, which the server turns into
 * the player's Play Games identity. Blocks the calling thread and answers JSON text.
 */
public final class KrtuworksPlayGames {
    private static final long CALL_SECONDS = 30;

    private static final AtomicBoolean STARTED = new AtomicBoolean(false);

    private KrtuworksPlayGames() {}

    /** Starts Play Games services, which signs the player in automatically; called once when the app starts. */
    public static String start() {
        if (STARTED.compareAndSet(false, true)) PlayGamesSdk.initialize(KrtuActivity.get().getApplicationContext());
        return "{}";
    }

    private static String none() {
        return "{}";
    }

    /**
     * `{"serverAuthCode": "..."}` for a player signed in to Play Games, `{}` when nobody is (Play Games v2 signs the
     * player in automatically at launch; the game does not open a sign-in of its own).
     */
    public static String serverAuthCode(String serverClientId) {
        if (serverClientId == null || serverClientId.isEmpty()) return none();
        final GamesSignInClient client = PlayGames.getGamesSignInClient(KrtuActivity.get());
        final CountDownLatch done = new CountDownLatch(1);
        final boolean[] signedIn = {false};
        client.isAuthenticated().addOnCompleteListener(task -> {
            signedIn[0] = task.isSuccessful() && task.getResult() != null && task.getResult().isAuthenticated();
            done.countDown();
        });
        final String[] code = {null};
        try {
            done.await(CALL_SECONDS, TimeUnit.SECONDS);
            if (!signedIn[0]) return none();
            final CountDownLatch asked = new CountDownLatch(1);
            client.requestServerSideAccess(serverClientId, false).addOnCompleteListener(task -> {
                if (task.isSuccessful()) code[0] = task.getResult();
                asked.countDown();
            });
            asked.await(CALL_SECONDS, TimeUnit.SECONDS);
            return code[0] == null || code[0].isEmpty() ? none() : new JSONObject().put("serverAuthCode", code[0]).toString();
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return none();
        } catch (Exception failed) {
            return none();
        }
    }
}
