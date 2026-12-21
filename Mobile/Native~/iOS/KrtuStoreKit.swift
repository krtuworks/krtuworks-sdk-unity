import Foundation
import StoreKit
import UIKit

/// StoreKit 2 for the Krtuworks SDK. Every method answers JSON text through its completion block. A paid transaction is
/// never finished here on its own: it stays unfinished until the SDK says the server granted it (`finish`), and the
/// signed transaction (JWS) is what the server verifies.
final class KrtuStoreKit: NSObject {
    private static let state = State()

    /// Listens for the transactions the store delivers outside a purchase call (approved later, bought on another device,
    /// left unfinished by an earlier launch). Called once, at launch.
    static func start() {
        state.start()
    }

    static func storefront(_ completion: @escaping (String) -> Void) {
        Task {
            let country = await Storefront.current?.countryCode ?? ""
            completion(json(["country": country]))
        }
    }

    static func listProducts(_ idsJson: String, completion: @escaping (String) -> Void) {
        Task {
            do {
                let ids = (try JSONSerialization.jsonObject(with: Data(idsJson.utf8)) as? [String]) ?? []
                let products = try await Product.products(for: ids)
                var out: [[String: Any]] = []
                for product in products {
                    var item: [String: Any] = ["id": product.id, "title": product.displayName, "localizedPrice": product.displayPrice]
                    item["currency"] = product.priceFormatStyle.currencyCode
                    item["priceMicros"] = micros(product.price)
                    if let subscription = product.subscription {
                        // What a purchase charges: the introductory offer when the player is eligible (the store applies it on its own), then the recurring price.
                        var phases: [[String: Any]] = []
                        if let intro = subscription.introductoryOffer, await subscription.isEligibleForIntroOffer {
                            phases.append([
                                "localizedPrice": intro.displayPrice, "currency": product.priceFormatStyle.currencyCode, "priceMicros": micros(intro.price),
                                "period": isoPeriod(intro.period), "cycles": intro.paymentMode == .payAsYouGo ? intro.periodCount : 1, "repeats": false,
                            ])
                        }
                        phases.append([
                            "localizedPrice": product.displayPrice, "currency": product.priceFormatStyle.currencyCode, "priceMicros": micros(product.price),
                            "period": isoPeriod(subscription.subscriptionPeriod), "cycles": 0, "repeats": true,
                        ])
                        item["phases"] = phases
                    }
                    out.append(item)
                }
                completion(json(["products": out]))
            } catch {
                completion(json(["error": "store_unavailable"]))
            }
        }
    }

    /// `accountToken` is a UUID text: StoreKit's appAccountToken. One purchase runs at a time in the process (two players or two SDK instances
    /// share the one sheet): a call meanwhile fails at once. The transaction the store answers with is this purchase's only when it carries this
    /// product and this order's token; any other is left unfinished for the sweep and the answer is `pending`.
    static func purchase(_ productId: String, accountToken: String, completion: @escaping (String) -> Void) {
        guard let slot = state.begin() else {
            completion(json(["kind": "failed", "reason": "purchase_busy"]))
            return
        }
        Task {
            defer { state.end(slot) }
            do {
                guard let product = try await Product.products(for: [productId]).first else {
                    completion(json(["kind": "failed", "reason": "product not found in the App Store"]))
                    return
                }
                var options: Set<Product.PurchaseOption> = []
                let token = UUID(uuidString: accountToken)
                if let token = token {
                    options.insert(.appAccountToken(token))
                }
                switch try await product.purchase(options: options) {
                case .success(let verification):
                    switch verification {
                    case .verified(let transaction):
                        state.remember(transaction, jws: verification.jwsRepresentation)
                        if PurchaseRules.belongs(product: transaction.productID, token: transaction.appAccountToken, toProduct: product.id, token: token) {
                            completion(json(["kind": "purchased", "proof": proof(transaction, jws: verification.jwsRepresentation)]))
                        } else {
                            completion(json(["kind": "pending"]))
                        }
                    case .unverified(_, let why):
                        completion(json(["kind": "failed", "reason": "the transaction did not verify on the device: \(why)"]))
                    }
                case .pending:
                    completion(json(["kind": "pending"]))
                case .userCancelled:
                    completion(json(["kind": "cancelled"]))
                @unknown default:
                    completion(json(["kind": "failed", "reason": "unknown purchase result"]))
                }
            } catch {
                completion(json(["kind": "failed", "reason": "\(error)"]))
            }
        }
    }

    /// The paid transactions the app has not finished. Waits for the store to hand over what it has pending (a purchase
    /// approved while the app was closed arrives a moment after launch), then answers what it has.
    static func listUnfinished(_ completion: @escaping (String) -> Void) {
        Task {
            await state.settled()
            completion(json(["proofs": await state.unfinishedProofs()]))
        }
    }

    /// Every transaction the store knows for this player, finished or not.
    static func listHistory(_ completion: @escaping (String) -> Void) {
        Task {
            var out: [[String: Any]] = []
            for await result in Transaction.all {
                if case .verified(let transaction) = result {
                    out.append(proof(transaction, jws: result.jwsRepresentation))
                }
            }
            completion(json(["proofs": out]))
        }
    }

    /// The server granted `transactionId`: finish it. A transaction the store no longer knows is finished already.
    static func finish(_ transactionId: String, completion: @escaping (String) -> Void) {
        Task {
            await state.finish(transactionId)
            completion(json([:]))
        }
    }

    /// The store's own refund request sheet for a transaction; only on the player's action.
    static func beginRefundRequest(_ transactionId: String, completion: @escaping (String) -> Void) {
        Task { @MainActor in
            guard let id = UInt64(transactionId),
                  let scene = UIApplication.shared.connectedScenes.first(where: { $0.activationState == .foregroundActive }) as? UIWindowScene
            else {
                completion(json(["error": "refund_unavailable"]))
                return
            }
            do {
                let status = try await Transaction.beginRefundRequest(for: id, in: scene)
                completion(json(["status": status == .success ? "success" : "cancelled"]))
            } catch {
                completion(json(["error": "refund_unavailable"]))
            }
        }
    }

    fileprivate static func proof(_ transaction: Transaction, jws: String) -> [String: Any] {
        ["store": "APP_STORE", "transactionId": String(transaction.id), "productId": transaction.productID, "payload": jws]
    }

    private static func micros(_ price: Decimal) -> Int64 {
        NSDecimalNumber(decimal: price * 1_000_000).int64Value
    }

    /// A StoreKit period as ISO 8601 (`P7D`, `P1W`, `P1M`, `P1Y`); empty for a unit this code does not know, which the SDK reads as no phases.
    private static func isoPeriod(_ period: Product.SubscriptionPeriod) -> String {
        switch period.unit {
        case .day: return "P\(period.value)D"
        case .week: return "P\(period.value)W"
        case .month: return "P\(period.value)M"
        case .year: return "P\(period.value)Y"
        @unknown default: return ""
        }
    }

    fileprivate static func json(_ value: [String: Any]) -> String {
        guard let data = try? JSONSerialization.data(withJSONObject: value), let text = String(data: data, encoding: .utf8) else { return "{}" }
        return text
    }

    /// The unfinished transactions seen so far, by id, with their signed form.
    private actor Unfinished {
        var held: [UInt64: (Transaction, String)] = [:]
        func put(_ transaction: Transaction, _ jws: String) { held[transaction.id] = (transaction, jws) }
        func take(_ id: UInt64) -> Transaction? { held.removeValue(forKey: id)?.0 }
        func all() -> [(Transaction, String)] { Array(held.values) }
        /// Whether the scan of what the last run left unfinished has ended.
        var scanned = false
        func scanEnded() { scanned = true }
    }

    /// What decides whose a transaction is, with no StoreKit in it.
    enum PurchaseRules {
        /// A transaction answers a purchase when it is of the product asked for and, when the order has a token, carries that token.
        static func belongs(product: String, token: UUID?, toProduct wantedProduct: String, token wantedToken: UUID?) -> Bool {
            if product != wantedProduct { return false }
            guard let wanted = wantedToken else { return true }
            return token == wanted
        }
    }

    /// The one purchase the process runs: begun by the first caller, free when it ends.
    struct PurchaseSlot {
        private var holder: Int?
        private var next = 0
        mutating func begin() -> Int? {
            if holder != nil { return nil }
            next += 1
            holder = next
            return next
        }
        mutating func end(_ slot: Int) {
            if holder == slot { holder = nil }
        }
    }

    private final class State {
        private let unfinished = Unfinished()
        private var listener: Task<Void, Never>?
        private var scan: Task<Void, Never>?
        private let lock = NSLock()
        private var slot = PurchaseSlot()

        /// The ticket of a purchase that may run, or nil while another one runs.
        func begin() -> Int? {
            lock.lock()
            defer { lock.unlock() }
            return slot.begin()
        }

        func end(_ ticket: Int) {
            lock.lock()
            defer { lock.unlock() }
            slot.end(ticket)
        }

        func start() {
            lock.lock()
            defer { lock.unlock() }
            if listener != nil { return }
            let held = unfinished
            // Transactions that arrive while the app runs.
            listener = Task.detached {
                for await result in Transaction.updates {
                    if case .verified(let transaction) = result, transaction.revocationDate == nil {
                        await held.put(transaction, result.jwsRepresentation)
                    }
                }
            }
            // Transactions the last run left unfinished.
            scan = Task.detached {
                for await result in Transaction.unfinished {
                    if case .verified(let transaction) = result, transaction.revocationDate == nil {
                        await held.put(transaction, result.jwsRepresentation)
                    }
                }
                await held.scanEnded()
            }
        }

        func remember(_ transaction: Transaction, jws: String) {
            let held = unfinished
            Task { await held.put(transaction, jws) }
        }

        /// The store hands what the last run left unfinished over as a sequence that ends: wait for that end (at most
        /// ten seconds), so the answer is complete however long the scan takes.
        func settled() async {
            start()
            for _ in 0..<100 {
                if await unfinished.scanned { return }
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
        }

        func unfinishedProofs() async -> [[String: Any]] {
            await unfinished.all().map { KrtuStoreKit.proof($0.0, jws: $0.1) }
        }

        func finish(_ transactionId: String) async {
            guard let id = UInt64(transactionId) else { return }
            if let transaction = await unfinished.take(id) {
                await transaction.finish()
            }
        }
    }
}

/// The C function the C# side calls: `method` is the name of one of the methods above, `args` a JSON array of text
/// arguments. The answer comes once through `reply`, with the request number.
public typealias KrtuReply = @convention(c) (Int32, UnsafePointer<CChar>) -> Void

@_cdecl("KrtuStoreKitCall")
public func krtuStoreKitCall(_ method: UnsafePointer<CChar>, _ args: UnsafePointer<CChar>, _ request: Int32, _ reply: KrtuReply) {
    let name = String(cString: method)
    let arguments = (try? JSONSerialization.jsonObject(with: Data(String(cString: args).utf8)) as? [String]) ?? []
    let answer: (String) -> Void = { text in text.withCString { reply(request, $0) } }
    func argument(_ index: Int) -> String { index < arguments.count ? arguments[index] : "" }
    switch name {
    case "start":
        KrtuStoreKit.start()
        answer("{}")
    case "storefront":
        KrtuStoreKit.storefront(answer)
    case "listProducts":
        KrtuStoreKit.listProducts(argument(0), completion: answer)
    case "purchase":
        KrtuStoreKit.purchase(argument(0), accountToken: argument(1), completion: answer)
    case "listUnfinished":
        KrtuStoreKit.listUnfinished(answer)
    case "listHistory":
        KrtuStoreKit.listHistory(answer)
    case "finish":
        KrtuStoreKit.finish(argument(0), completion: answer)
    case "beginRefundRequest":
        KrtuStoreKit.beginRefundRequest(argument(0), completion: answer)
    default:
        answer("{\"error\":\"bridge_failed\"}")
    }
}
