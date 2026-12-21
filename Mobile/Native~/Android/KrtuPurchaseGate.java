package com.krtuworks.sdk.mobile;

import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.function.LongSupplier;

/**
 * Who may buy and which answer is whose, without Play Billing in it: the process holds one purchase at a time (two players, two SDK instances
 * and two engine layers share the one sheet Play can show), the sheet is opened by a task that first asks whether its attempt is still the
 * one wanted, and an answer of Play ends an attempt only when its purchase carries that attempt's account token, or when no other sheet
 * can have been the one answered. What this class cannot tell ends nothing: the attempt keeps waiting for an answer that names its
 * purchase, and answers `pending` when its time runs out.
 */
final class KrtuPurchaseGate {
    /** What the listener of Play heard, reduced to what the decision needs. */
    enum Reply { OK, ITEM_ALREADY_OWNED, USER_CANCELED, OTHER }

    enum Verdict {
        /** The answer is not this attempt's: nothing ends, the purchase it names is found by the unfinished-purchase sweep. */
        NOT_OURS,
        PURCHASED,
        /** Paid later (a payment that waits for approval) or scheduled for the renewal (a deferred replacement). */
        PENDING,
        CANCELLED,
        FAILED,
        /** Play said OK without naming a purchase of this attempt: what the player owns is looked at. */
        LOOKUP,
        ALREADY_OWNED
    }

    enum PurchaseState { PURCHASED, PENDING, OTHER }

    /** The sha256 of a purchase token as lowercase hex: the fingerprint the server keeps and sends instead of the token. */
    static String fingerprintOf(String purchaseToken) {
        try {
            byte[] digest = MessageDigest.getInstance("SHA-256").digest(purchaseToken.getBytes(StandardCharsets.UTF_8));
            StringBuilder hex = new StringBuilder();
            for (byte b : digest) hex.append(String.format("%02x", b));
            return hex.toString();
        } catch (NoSuchAlgorithmException impossible) {
            throw new IllegalStateException(impossible);
        }
    }

    /** Whether an owned purchase is the one a replacement names: it is of the product and its token has one of the fingerprints the server sent. */
    static boolean isReplaced(List<String> products, String purchaseToken, String productId, List<String> fingerprints) {
        return products.contains(productId) && purchaseToken != null && fingerprints.contains(fingerprintOf(purchaseToken));
    }

    /** One purchase the device's Play account holds, as far as finding the one a replacement names needs. */
    static final class Held {
        final List<String> products;
        final String purchaseToken;
        /** The obfuscated account id the purchase was made with; null when Play named none. */
        final String accountToken;

        Held(List<String> products, String purchaseToken, String accountToken) {
            this.products = products;
            this.purchaseToken = purchaseToken;
            this.accountToken = accountToken;
        }
    }

    /** Why a replacement found no purchase to replace, or that it found one. */
    enum Replaced {
        FOUND,
        /** The device holds a purchase of the product that is another Krtuworks account's: it names an account token and it is none of this account's. */
        OTHER_PLAYER,
        /** The device holds no purchase of the product at all: another Google account bought it. */
        OTHER_GOOGLE_ACCOUNT,
        /** The device holds a purchase of the product that may be this account's but whose token the server has not read yet. */
        NOT_KNOWN_YET
    }

    static final class ReplacedFound {
        final Replaced kind;
        /** The purchase of the held list that is to be replaced, or -1. */
        final int index;

        ReplacedFound(Replaced kind, int index) {
            this.kind = kind;
            this.index = index;
        }
    }

    /**
     * The purchase a replacement names among those the device holds, or why there is none. `fingerprints` are the server's known tokens of the
     * subscription; `accountTokens` the account tokens of this account's orders for it, `accountTokensComplete` when no order of this account is
     * missing from that list (one that is not in it then belongs to another account). Only a purchase that names an account token of its own, which
     * is none of this account's, from a complete list, is another account's. A purchase whose account token is this account's but whose token the
     * server has not read is never called another account's; neither is one that names no account token (Play may leave it out, as for a
     * subscription bought again from the store) or one whose account token cannot be judged from an incomplete list: all of these are not known yet.
     */
    static ReplacedFound findReplaced(List<Held> held, String productId, List<String> fingerprints, List<String> accountTokens, boolean accountTokensComplete) {
        boolean holdsProduct = false;
        boolean maybeOurs = false;
        for (int i = 0; i < held.size(); i++) {
            Held purchase = held.get(i);
            if (!purchase.products.contains(productId)) continue;
            if (isReplaced(purchase.products, purchase.purchaseToken, productId, fingerprints)) return new ReplacedFound(Replaced.FOUND, i);
            holdsProduct = true;
            if (purchase.accountToken == null || accountTokens.contains(purchase.accountToken)) maybeOurs = true;
        }
        if (!holdsProduct) return new ReplacedFound(Replaced.OTHER_GOOGLE_ACCOUNT, -1);
        return new ReplacedFound(maybeOurs || !accountTokensComplete ? Replaced.NOT_KNOWN_YET : Replaced.OTHER_PLAYER, -1);
    }

    /** The sheet is known to be open, known not to be, or neither. */
    private enum Sheet { UNKNOWN, OPEN, CLOSED }

    private enum Turn { WANTED, CLAIMED, CANCELLED }

    /** One purchase Play reported. */
    static final class Reported {
        final List<String> products;
        /** The obfuscated account id the purchase was made with; null when Play named none. */
        final String accountToken;
        final PurchaseState state;

        Reported(List<String> products, String accountToken, PurchaseState state) {
            this.products = products;
            this.accountToken = accountToken;
            this.state = state;
        }
    }

    static final class Decision {
        final Verdict verdict;
        /** The purchase of the reported list the verdict is about, or -1. */
        final int index;

        Decision(Verdict verdict, int index) {
            this.verdict = verdict;
            this.index = index;
        }
    }

    /** An answer of Play and the attempt it ends. */
    static final class Heard {
        final Attempt attempt;
        final Decision decision;

        private Heard(Attempt attempt, Decision decision) {
            this.attempt = attempt;
            this.decision = decision;
        }
    }

    /** What a caller that stopped waiting for the sheet's task learns. */
    enum Left { NEVER_OPENED, MAY_BE_OPEN }

    final class Attempt {
        final String productId;
        final String accountToken;
        private final long expiresAt;
        private final CountDownLatch answered = new CountDownLatch(1);
        private boolean deferred;
        private Turn turn = Turn.WANTED;
        private Sheet sheet = Sheet.UNKNOWN;
        /** The caller returned without an answer while the sheet may be open: the listener's answer releases the gate. */
        private boolean orphaned;
        private boolean settled;
        private Decision decision;
        private String answer;

        private Attempt(String productId, String accountToken, long expiresAt) {
            this.productId = productId;
            this.accountToken = accountToken;
            this.expiresAt = expiresAt;
        }

        /** A deferred replacement: Play answers it with no purchase, the new one appears at the renewal. */
        void deferred() {
            synchronized (lock) {
                deferred = true;
            }
        }

        /** The sheet's task, right before it opens the sheet: true only while this attempt is still the one wanted. */
        boolean claim() {
            synchronized (lock) {
                if (turn != Turn.WANTED || current != this) return false;
                turn = Turn.CLAIMED;
                // Every answer without a purchase heard until now was an earlier sheet's: this sheet did not exist.
                certain = nameless.size();
                unheard.add(this);
                if (unheard.size() > MAX_UNHEARD) unheard.remove(0);
                trimNamelessLocked();
                return true;
            }
        }

        /** The sheet's task ended: whether Play opened the sheet. */
        void launchEnded(boolean opened) {
            synchronized (lock) {
                sheet = opened ? Sheet.OPEN : Sheet.CLOSED;
                if (!opened) {
                    unheard.remove(this);
                    trimNamelessLocked();
                }
                if (!opened && orphaned) releaseLocked(this);
            }
        }

        /**
         * The caller's wait for the sheet's task ran out. An attempt whose task has not started is cancelled, so the task opens nothing;
         * once the task started, or ended with an open sheet, nobody can say the sheet is not there.
         */
        Left abandonLaunch() {
            synchronized (lock) {
                if (turn == Turn.WANTED) {
                    turn = Turn.CANCELLED;
                    return Left.NEVER_OPENED;
                }
                if (turn == Turn.CANCELLED || sheet == Sheet.CLOSED) return Left.NEVER_OPENED;
                orphaned = true;
                return Left.MAY_BE_OPEN;
            }
        }

        /** What this attempt makes of an answer of Play. */
        Decision decide(Reply reply, List<Reported> purchases) {
            switch (reply) {
                case OK: {
                    if (purchases == null || purchases.isEmpty()) {
                        // A deferred change is scheduled and nothing was paid; any other answer without a purchase is looked up.
                        synchronized (lock) {
                            return new Decision(deferred ? Verdict.PENDING : Verdict.LOOKUP, -1);
                        }
                    }
                    int index = matching(purchases);
                    if (index < 0) return new Decision(Verdict.NOT_OURS, -1);
                    switch (purchases.get(index).state) {
                        case PURCHASED: return new Decision(Verdict.PURCHASED, index);
                        case PENDING: return new Decision(Verdict.PENDING, index);
                        default: return new Decision(Verdict.FAILED, index);
                    }
                }
                case ITEM_ALREADY_OWNED: return new Decision(Verdict.ALREADY_OWNED, -1);
                case USER_CANCELED: return new Decision(Verdict.CANCELLED, -1);
                default: return new Decision(Verdict.FAILED, -1);
            }
        }

        /** The purchase made with this attempt's token for this attempt's product, or -1. */
        private int matching(List<Reported> purchases) {
            for (int i = 0; i < purchases.size(); i++) {
                Reported purchase = purchases.get(i);
                if (purchase.products.contains(productId) && accountToken != null && accountToken.equals(purchase.accountToken)) return i;
            }
            return -1;
        }

        /** The listener's answer for this attempt; a caller that already left lets the gate go. */
        void settle(Decision decided, String text) {
            synchronized (lock) {
                if (settled) return;
                settled = true;
                decision = decided;
                answer = text;
                if (orphaned) releaseLocked(this);
            }
            answered.countDown();
        }

        /** Waits for the listener's answer; false when none came in time. */
        boolean await(long seconds) throws InterruptedException {
            return answered.await(seconds, TimeUnit.SECONDS);
        }

        Decision decision() {
            synchronized (lock) {
                return decision;
            }
        }

        String answer() {
            synchronized (lock) {
                return answer;
            }
        }
    }

    /** The most sheets whose answer is awaited at once: the oldest are given up past it. */
    static final int MAX_UNHEARD = 8;

    private final Object lock = new Object();
    /**
     * The attempts whose sheet was opened and whose answer was not heard yet, oldest first. An attempt past its time stays here for one more
     * hold, because its late answer may arrive while a newer attempt holds the gate; then it is given up, as is the oldest past
     * `MAX_UNHEARD`.
     */
    private final List<Attempt> unheard = new ArrayList<>();
    /**
     * The answers that named no purchase and were not yet tied to a sheet: each is some unheard sheet's answer (Play answers a sheet at
     * most once), and which one is not known. The first `certain` of them were heard before the open attempt's sheet existed, so they
     * are other sheets'.
     */
    private final List<Reply> nameless = new ArrayList<>();
    private int certain;
    private final LongSupplier clock;
    private final long holdMillis;
    private Attempt current;

    /**
     * `clock` must be a monotonic one (milliseconds that never jump with the phone's date). `holdMillis` is how long an attempt may keep
     * the gate: past it a purchase whose end was never heard stops blocking the next one.
     */
    KrtuPurchaseGate(LongSupplier clock, long holdMillis) {
        this.clock = clock;
        this.holdMillis = holdMillis;
    }

    /** The attempt of a new purchase, or null while another one holds the process. */
    Attempt begin(String productId, String accountToken) {
        synchronized (lock) {
            if (liveLocked() != null) return null;
            current = new Attempt(productId, accountToken, clock.getAsLong() + holdMillis);
            return current;
        }
    }

    /**
     * What an answer of Play ends, or null when it ends nothing of the open attempt. An answer that names a purchase belongs to the
     * attempt whose product and account token it carries. An answer that names none carries no identity: it is the open attempt's own
     * when no other unanswered sheet of this process can be the one it answers. While one can, it ends nothing and the open attempt keeps
     * waiting for an answer that names its purchase, until its time is out. No order of Play's answers is relied on: the open
     * attempt is answered by a nameless answer only when the nameless answers heard since its sheet opened are more than the
     * other sheets that can still be unanswered, and then only when they all say the same thing.
     */
    Heard hear(Reply reply, List<Reported> purchases) {
        synchronized (lock) {
            sweepLocked();
            Attempt open = liveLocked();
            if (purchases != null && !purchases.isEmpty()) {
                if (open != null && open.matching(purchases) >= 0) {
                    unheard.remove(open);
                    // Its answer named its purchase: every nameless answer so far was another sheet's.
                    certain = nameless.size();
                    trimNamelessLocked();
                    return new Heard(open, open.decide(reply, purchases));
                }
                for (Attempt earlier : unheard) {
                    if (earlier.matching(purchases) >= 0) {
                        unheard.remove(earlier);
                        break;
                    }
                }
                trimNamelessLocked();
                return null;
            }
            nameless.add(reply);
            trimNamelessLocked();
            if (open == null || !unheard.contains(open)) return null;
            int others = unheard.size() - 1 - certain;
            List<Reply> since = nameless.subList(certain, nameless.size());
            if (since.size() <= others) return null;
            for (Reply heard : since) {
                if (heard != reply) return null;
            }
            unheard.remove(open);
            nameless.remove(nameless.size() - 1);
            certain = nameless.size();
            trimNamelessLocked();
            return new Heard(open, open.decide(reply, purchases));
        }
    }

    /** Gives up the sheets whose answer did not come in time. */
    private void sweepLocked() {
        long now = clock.getAsLong();
        unheard.removeIf(attempt -> now >= attempt.expiresAt + holdMillis);
        trimNamelessLocked();
    }

    /** Keeps the nameless answers to the sheets that can still be answered: one answer per unheard sheet at most, the oldest dropped first. */
    private void trimNamelessLocked() {
        while (nameless.size() > unheard.size()) {
            nameless.remove(0);
            if (certain > 0) certain--;
        }
        if (certain > nameless.size()) certain = nameless.size();
    }

    /** How many sheets still wait for their answer. */
    int unheardCount() {
        synchronized (lock) {
            sweepLocked();
            return unheard.size();
        }
    }

    /** The attempt Play's answers belong to, or null when no purchase is open. */
    Attempt current() {
        synchronized (lock) {
            return liveLocked();
        }
    }

    /**
     * The caller is done with `attempt`. True when it must answer `pending` whatever it found: the sheet may still be open and no answer
     * was heard, so the gate stays with the attempt until its answer comes or its time is out.
     */
    boolean leave(Attempt attempt) {
        synchronized (lock) {
            if (attempt.turn == Turn.WANTED) attempt.turn = Turn.CANCELLED;
            boolean open = !attempt.settled && attempt.turn == Turn.CLAIMED && attempt.sheet != Sheet.CLOSED;
            if (open) {
                attempt.orphaned = true;
                return true;
            }
            releaseLocked(attempt);
            return false;
        }
    }

    private Attempt liveLocked() {
        if (current != null && clock.getAsLong() >= current.expiresAt) current = null;
        return current;
    }

    private void releaseLocked(Attempt attempt) {
        if (current == attempt) current = null;
    }
}
