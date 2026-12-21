package com.krtuworks.sdk.mobile;

import com.google.android.gms.tasks.Tasks;
import com.google.android.play.core.integrity.IntegrityManagerFactory;
import com.google.android.play.core.integrity.StandardIntegrityManager;
import com.google.android.play.core.integrity.StandardIntegrityManager.PrepareIntegrityTokenRequest;
import com.google.android.play.core.integrity.StandardIntegrityManager.StandardIntegrityToken;
import com.google.android.play.core.integrity.StandardIntegrityManager.StandardIntegrityTokenProvider;
import com.google.android.play.core.integrity.StandardIntegrityManager.StandardIntegrityTokenRequest;

import org.json.JSONObject;

import java.util.concurrent.TimeUnit;

/**
 * Play Integrity (standard requests) for the Krtuworks SDK: a token whose request hash is the server's challenge, which the
 * server has Google decode. The token provider is prepared once per Cloud project and prepared again when a request fails
 * (Google drops a provider after a while). Blocks the calling thread and answers JSON text.
 */
public final class KrtuworksIntegrity {
    private static final long CALL_SECONDS = 30;

    private static StandardIntegrityTokenProvider provider;
    private static long providerProject;

    private KrtuworksIntegrity() {}

    private static synchronized StandardIntegrityTokenProvider providerFor(long project, boolean fresh) throws Exception {
        if (!fresh && provider != null && providerProject == project) return provider;
        final StandardIntegrityManager manager = IntegrityManagerFactory.createStandard(KrtuActivity.get().getApplicationContext());
        provider = Tasks.await(manager.prepareIntegrityToken(PrepareIntegrityTokenRequest.builder().setCloudProjectNumber(project).build()), CALL_SECONDS, TimeUnit.SECONDS);
        providerProject = project;
        return provider;
    }

    private static String ask(long project, String requestHash, boolean fresh) throws Exception {
        final StandardIntegrityToken token = Tasks.await(
            providerFor(project, fresh).request(StandardIntegrityTokenRequest.builder().setRequestHash(requestHash).build()), CALL_SECONDS, TimeUnit.SECONDS);
        return token.token();
    }

    /** `{"token": "..."}` for the challenge, `{"error": "licence_proof_unavailable"}` when Play Integrity gives none. */
    public static String token(String cloudProjectNumber, String requestHash) {
        try {
            final long project = Long.parseLong(cloudProjectNumber);
            String token;
            try {
                token = ask(project, requestHash, false);
            } catch (Exception first) {
                token = ask(project, requestHash, true);
            }
            return new JSONObject().put("token", token).toString();
        } catch (InterruptedException interrupted) {
            Thread.currentThread().interrupt();
            return "{\"error\":\"licence_proof_unavailable\"}";
        } catch (Exception failed) {
            return "{\"error\":\"licence_proof_unavailable\"}";
        }
    }
}
