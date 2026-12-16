# ExzileGames Integrity Service

One Play Integrity and purchase verifier for every ExzileGames Android game, deployed to Cloud Run.

- `POST /v1/verify`: checks a Play Integrity token bound to a store action (`checkout`, `recover`).
- `POST /v1/verify-purchase`: checks the integrity token, then the purchase with the Play Developer API
  (one-time products, or subscriptions when `Subscription` is true).
- `GET /health`

Each game's client hashes its requests with its own prefix (`IntegrityRequest.Prefixes`). The tests pin those
hashes, so a change here can't silently break a shipped client.

## Why there is one deployment per game

A game asks Play Integrity for a token tied to its own Google Cloud project number, and only that project can
decode it. So each game keeps its verifier in its own project, all built from this one source:

| Game | Cloud Run service | Project | `GAMES` / `DEFAULT_PACKAGE` |
| --- | --- | --- | --- |
| Germz | `germz-integrity` (us-central1) | `germz-integrity` | `com.exzilegames.germz` |
| Creature Breakout 3D | `creature-breakout-integrity` (us-central1) | `monster-rampage-ccabe` | `com.monsterrampage.game` |
| Coin Clipper | `coinclipper-integrity-service` (us-central1) | `coin-clipper-exzile` | `com.exzile.coinclipper` |
| Old School Fishing | `fishing-integrity` (us-east1) | `old-school-fishing` | `com.oldschoolfishing.game` |

Coin Clipper sends its package and has no registered prefix, so its requests hash as `com.exzile.coinclipper:store:v1`.

## Entitlements (apps that sell "Pro")

Setting `ENTITLEMENT_PACKAGE` on a deployment adds store receipt validation that returns a signed "pro"
entitlement token (ES256), server-clock free trials, and refund notifications, under `/v1/entitlements`:

- `POST /android` `{purchaseToken, productId, isSubscription}` and `POST /apple` `{transactionId, productId}`
  → `{valid, message, entitlementToken?}`
- `POST /startTrial` `{installId, platform}` → `{valid, message, trialExpiresAt, entitlementToken?}`
- `POST /revoked` `{ids:[sha256("android:"+purchaseToken), ...]}` (up to 100) → `{revoked:[ids]}`: for games that deliver
  purchases themselves (currency, passes) and take back refunded ones. Only hashed ids travel, never tokens. A deployment
  that only needs this and the refund notifications can leave the signing key and Apple secrets unset.
- `POST /googlePlayNotification` (Pub/Sub push of Play RTDN) and `POST /appStoreNotification` (App Store
  Server Notifications v2) mark refunded receipts `revoked`; a revoked receipt then answers
  `{valid:false, message:"Purchase was refunded."}` and never re-activates (App Store `REFUND_REVERSED` restores it).

Notification security:

- Play: only Pub/Sub pushes carrying a Google OIDC token for `RTDN_PUSH_AUDIENCE` (the endpoint URL) issued to
  `RTDN_PUSH_SERVICE_ACCOUNT` are accepted; with either unset, every request is 401. Only voided purchases (refunds),
  `SUBSCRIPTION_REVOKED` (12) and `ONE_TIME_PRODUCT_CANCELED` (2) revoke. Unreadable messages are acknowledged so
  Pub/Sub doesn't redeliver them forever.
- Apple: the signed payload and its `signedTransactionInfo` must chain to Apple Root CA - G3 (built in) with Apple's
  intermediate/leaf marker extensions, and `bundleId` must match `APPLE_BUNDLE_ID` (defaults to the package).

Play RTDN wiring per app (Vexio3D shown): topic `play-rtdn` with publisher role for
`google-play-developer-notifications@system.gserviceaccount.com`, service account `rtdn-push`, and push subscription
`play-rtdn-push` with `--push-auth-service-account rtdn-push@… --push-auth-token-audience <endpoint URL>`; then set the
topic `projects/<project>/topics/play-rtdn` under Play Console → Monetization setup.

Records live in Firestore (`purchaseReceipts`, `trials`, `rateLimits`), keyed exactly like Vexio3D's former
Firebase functions (deleted 2026-12-16; source at Vexio3D tag `archive/validation-service-firebase`). Settings: `ENTITLEMENT_ISSUER`,
`ENTITLEMENT_KID`, `ENTITLEMENT_TTL_DAYS` (7), `TRIAL_DURATION_DAYS` (14), `ENTITLEMENT_FIRESTORE_PROJECT`, and the
secrets `ENTITLEMENT_PRIVATE_KEY`, `APPLE_KEY_ID`, `APPLE_ISSUER_ID`, `APPLE_PRIVATE_KEY` (base64 PEM).

| App | Cloud Run service | Project | Base URL the app uses |
| --- | --- | --- | --- |
| Vexio3D | `vexio3d-entitlements` (us-central1) | `vexio3d` | `https://vexio3d-entitlements-750559296754.us-central1.run.app/v1/entitlements` |
| Creature Breakout 3D (refunds only) | `creature-breakout-integrity` (us-central1) | `monster-rampage-ccabe` | `https://creature-breakout-integrity-141250370351.us-central1.run.app/v1/entitlements` |

```
gcloud run deploy vexio3d-entitlements --source IntegrityService --region us-central1 --project vexio3d \
  --service-account 750559296754-compute@developer.gserviceaccount.com --allow-unauthenticated \
  --set-env-vars ENTITLEMENT_PACKAGE=com.exzile.vexio3d,ENTITLEMENT_ISSUER=vexio3d-validation,ENTITLEMENT_FIRESTORE_PROJECT=vexio3d,GAMES=com.exzile.vexio3d,DEFAULT_PACKAGE=com.exzile.vexio3d,RTDN_PUSH_AUDIENCE=https://vexio3d-entitlements-750559296754.us-central1.run.app/v1/entitlements/googlePlayNotification,RTDN_PUSH_SERVICE_ACCOUNT=rtdn-push@vexio3d.iam.gserviceaccount.com \
  --set-secrets ENTITLEMENT_PRIVATE_KEY=ENTITLEMENT_PRIVATE_KEY:1,APPLE_KEY_ID=APPLE_KEY_ID:1,APPLE_ISSUER_ID=APPLE_ISSUER_ID:1,APPLE_PRIVATE_KEY=APPLE_PRIVATE_KEY:1
```

Subscriptions use the Play v2 API: active, or cancelled with paid time left, for the validated product (the
v1 "payment received" rule). Pin clients to Google's intermediate `WR2` and root `GTS Root R1`/`R4`, not the
rotating leaf certificate.

The service account needs "View financial data" for its game in Play Console.

## Deploy

```
gcloud run deploy germz-integrity --source IntegrityService --region us-central1 --project germz-integrity \
  --set-env-vars GAMES=com.exzilegames.germz,DEFAULT_PACKAGE=com.exzilegames.germz
```

Keep each service's existing `--service-account` and `--build-service-account`. Cloud Run keeps the
previous revision, so rolling back is `gcloud run services update-traffic <service> --to-revisions <old>=100`.

## Test

```
dotnet run --project IntegrityService.Tests/ExzileGames.IntegrityService.Tests.csproj
```
