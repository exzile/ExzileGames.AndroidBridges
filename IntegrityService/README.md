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
| Old School Fishing | `fishing-integrity` (us-east1) | project 497006139129 | still its own copy; move when its next release ships |

Coin Clipper sends its package and has no registered prefix, so its requests hash as `com.exzile.coinclipper:store:v1`.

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
