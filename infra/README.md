# Orbit infrastructure

## Contents

- [Layout and providers](#layout-and-providers)
- [AI cost controls and evaluation credentials](#ai-cost-controls-and-evaluation-credentials)
- [Free-service Terraform updates](#free-service-terraform-updates)
- [Staging API image source](#staging-api-image-source)
- [Production API image source](#production-api-image-source)
- [Startup migrations and long migrations](#startup-migrations-and-long-migrations)
- [SSM parameters](#ssm-parameters)
- [Plan and apply](#plan-and-apply)
- [Production database access](#production-database-access)
- [Production web routing](#production-web-routing)
- [API release admission](#api-release-admission)
- [Stripe webhook endpoint version](#stripe-webhook-endpoint-version)
- [Store-review sign-in](#store-review-sign-in)
- [Migration lock budget](#migration-lock-budget)
- [Production plan monitor](#production-plan-monitor)
- [Landing content security policy](#landing-content-security-policy)

[staging.md](staging.md) covers the staging reseed, the staging database access, and the staging pinger. [email-and-bot-protection.md](email-and-bot-protection.md) covers SES, the dead-letter queue, Turnstile, and the DNS check.

## Layout and providers

The main Terraform state owns the Render production resources and the staging services. It also owns the Cloudflare DNS and Turnstile, and the AWS SSM parameters. These files hold the resources:

- `production.tf` imports the live API and declares the production services. `staging.tf` declares the staging services.
- `configuration.tf` owns the environment groups and their SSM inputs.
- `cloudflare.tf`, `ses.tf` and `uploads.tf` own the DNS and Turnstile, the SES identities, and the S3 uploads bucket with its IAM users.
- `staging-database/` is a separate Terraform root. It owns only the staging Postgres, its environment group, and the link to the staging API.

The Render provider reads `RENDER_API_KEY`. The Cloudflare provider reads `CLOUDFLARE_API_TOKEN`. The AWS provider uses the default credential chain in `us-east-2`. The main S3 state holds decrypted SecureString values, so restrict access to it. Keep the import block of the API.

Apply a change to `aws_iam_user_policy.uploads` before you release the API code that needs it. Without the policy, S3 denies the list call, and account erasures stay scheduled.

## AI cost controls and evaluation credentials

Create a separate evaluation project in OpenAI Platform with its own budget and key. Store the key as a SecureString at `/orbit/<environment>/api/AI__EvalApiKey`. Terraform reads the parameter and does not create it. An absent parameter omits `AI__EvalApiKey` from the environment group. An absent or empty runtime key blocks each evaluation call before dispatch.

The parameter `/orbit/<environment>/api/StagingEval__AccountIds` holds the evaluation account UUIDs, separated by commas. It reaches the API through the environment group. Do not set a service-level override. These accounts use the evaluation key.

`AI__EvalDailyBudgetUsd` is `0.50` in code and in `production_api_values`. `staging_api_values` sets it to `1.20`. All evaluation accounts of one environment share one UTC daily ceiling that includes unsettled reservations. This holds when `astra_eval_unmetered` is on. A reservation error prevents the dispatch, and a settlement error keeps the reservation.

## Free-service Terraform updates

Render provider v1.9.1 always sends `MaintenanceMode` in the web service update body ([provider source](https://github.com/render-oss/terraform-provider-render/blob/v1.9.1/internal/provider/webservice/resource/internal/update.go#L53)), and Render rejects that field for a free-plan service. A targeted apply that updates `render_web_service.staging_api` or `render_web_service.staging_web` fails until [provider issue 80](https://github.com/render-oss/terraform-provider-render/issues/80) is fixed. Change these two services through the Render API or the dashboard, and keep the Terraform values equal.

## Staging API image source

`render_web_service.staging_api` declares the public image `ghcr.io/<GHCR_OWNER>/orbit-api` with `staging_api_digest` as its first digest. Terraform ignores later digest changes, so `.github/workflows/release.yml` owns the releases. A plan targeted to this service must show no change. Switch an image source through the Render API, never through Terraform.

Before each deploy, both API release jobs read `imagePath` of the service. When it names `orbit-api` of another owner, the job sets the pushed image with [`PATCH /v1/services/{serviceId}`](https://api-docs.render.com/reference/update-service). GHCR [creates a new package as private](https://docs.github.com/en/packages/learn-github-packages/configuring-a-packages-access-control-and-visibility), so make it public in the package settings before the release. Before each Render request, `render_require_public_image` of `.github/scripts/render-release.sh` pulls the image anonymously and stops the job with the package name when the pull fails.

The staging job of **Actions > Release API** builds and pushes the image. Then it requests `imageUrl=ghcr.io/<GHCR_OWNER>/orbit-api@sha256:...` and requires HTTP 201 with that image reference. It polls the returned deploy until the deploy is `live`. The job uses the `staging` environment secret `RENDER_API_KEY` and the variable `RENDER_STAGING_SERVICE_ID`.

## Production API image source

`render_web_service.production_api` keeps the imported service `srv-d6tc2isr85hc739bf75g`, named `orbit-api`. It keeps the `starter` plan, the domain `api.useorbit.org`, and a shutdown delay of 300 seconds. It pulls the public image `ghcr.io/<GHCR_OWNER>/orbit-api`. `production_api_digest` seeds the image, and `.github/workflows/release.yml` owns later releases.

Each image build uses no GitHub Actions layer cache, because BuildKit [sets no time limit on a cached layer download](https://github.com/moby/buildkit/blob/master/cache/remotecache/gha/gha.go).

The staging job builds the selected commit once and records `payload.image_digest` in a successful GitHub staging deployment. The production job reads that record and does not build the commit again.

Production keeps the main-only selection and the healthy staging admission. The production job also reads the recorded image under the current repository owner, because a repository transfer can leave an older image with the former owner.

The override `force_unstaged` bypasses the staging admission. It promotes a successful staging digest record when the registry gives that image. Without such a record or image, it builds the commit again. A normal release then stops, so release that commit to staging again.

## Startup migrations and long migrations

Both API environment groups set `Database__MigrateOnStartup=true`. Remove a service-level override `false` if one exists. A migration error stops the startup, so `/health` cannot pass. Each migration must work with the old instance, which stays in service until the new instance is ready.

Render gives a new instance [15 minutes to pass the health checks](https://render.com/docs/health-checks#handling-failures). Then it cancels the deploy. The migration command timeout is 180 seconds for each command. The lock waits, the retries, and all migrations that wait to run share the 15 minutes. If the batch cannot fit, split it into bounded expand-contract migrations and resumable backfills.

For a long batch that already exists, run `/app/efbundle` from the staging-verified image digest. Use operator compute with the production session credentials. Take a fresh completed export first. Run the bundle before the production release, and require exit code zero. Never raise the poll time of the workflow to pass the startup limit.

## SSM parameters

Create each SecureString in SSM Parameter Store in `us-east-2` before the plan. The path is `/orbit/<environment>/api/<Key>` for the API and `/orbit/<environment>/web/SENTRY_DSN` for the web service. `<environment>` is `production` or `staging`.

| Parameters | Where |
| --- | --- |
| The keys in `api_secret_keys` of `infra/configuration.tf` | Both API environments |
| `StagingEval__AccountIds` | Both API environments |
| `AI__EvalApiKey` (optional) | Both API environments |
| `REVIEW_ACCOUNT_CODE`, `REVIEW_ACCOUNT_EMAIL` | Production API only |
| `TEST_ACCOUNTS` | Staging API only. Comma-separated `email:code` entries. An entry `email:code:pro` gives the account lifetime Pro at sign-in. |
| `Stripe__ProProductId` and the four `Stripe__*PriceId*` keys (String parameters) | Staging API only |
| `SENTRY_DSN` | Each web service |

Terraform generates `Auth__BffForwardingSecret`, `BotProtection__SecretKey`, `BotProtection__SmokeBypassSecret`, the SES credentials, and the S3 credentials. Do not create them by hand.

Generate each staging secret for staging alone. The staging Stripe secrets hold test-mode credentials. The staging webhook endpoint is `https://api-staging.useorbit.org/api/subscriptions/webhook`. The staging Pub/Sub push subscription for Google Play uses `https://api-staging.useorbit.org/api/subscriptions/play/rtdn` as its endpoint and its OIDC audience. Its token issuer is `GooglePlay__RtdnServiceAccountEmail`.

## Plan and apply

Set `RENDER_API_KEY` and `CLOUDFLARE_API_TOKEN` in the shell, and provide the AWS credentials through the default chain. Make a local `local.tfvars` file in the `infra` folder with the image digests and the approved domain and database network settings. `example.tfvars` shows the shape. Copy the production Postgres IP allow list from the Render Networking screen into `production_postgres_ip_allow_list`. Terraform uses it only when it creates the production database, and the default `[]` fails its precondition.

Check both database resources in each plan. Neither may be replaced. Terraform ignores later changes to `database_name` and `database_user`. It also ignores later changes to `ip_allow_list` of production, so an apply never writes an old operator address back.

The manual Release workflow of `orbit-ui-mobile` deploys the web images, and Terraform ignores digest changes after the first apply.

With Render provider v1.9.1, a web service update builds the image reference from the planned tag and ignores the digest. Run the `check-web-plan.mjs` guard of the sequence below on the saved plan before each local apply. It blocks an update, a replacement, or a deletion of a web service, and it names the changed attributes. For a deliberate change, apply the reviewed plan, redeploy the approved digest through `orbit-ui-mobile`, and verify the live `imagePath`.

After each apply, read the live `imagePath` of each web service with `GET https://api.render.com/v1/services/<service-id>`. It must equal `ghcr.io/<GHCR_OWNER>/orbit-web@sha256:<approved digest>`. Never use the Terraform digest variables as the expected value. If an image differs, stop the applies and redeploy the approved digest.

The provider requests a deploy after each service update. Set `RENDER_SKIP_DEPLOY_AFTER_SERVICE_UPDATE=true` for each targeted apply that updates a service ([provider source](https://github.com/render-oss/terraform-provider-render/blob/v1.9.1/internal/provider/provider.go#L249)). Cancel a deploy that starts, unless it is an intended release of the same commit.

```sh
terraform -chdir=infra init
terraform -chdir=infra validate
terraform -chdir=infra plan -var-file=local.tfvars -out=local.tfplan
terraform -chdir=infra show -json local.tfplan | node infra/check-web-plan.mjs
terraform -chdir=infra apply local.tfplan
```

## Production database access

The production allow list lives in the Render API, and Terraform ignores it after the create. The entry `operator mac` holds the address of the operator. `.github/scripts/postgres-access.sh` replaces only that entry with the current public IPv4 `/32`. It keeps every other entry. The hosted Render MCP server cannot name its addresses, so it never reads production.

Set `RENDER_API_KEY`. Set `POSTGRES_ID` to the `dpg-` id of `orbit-production` from the Render dashboard. Run this command from the repository root:

```sh
bash .github/scripts/postgres-access.sh operator-mac && render psql "$POSTGRES_ID" -c 'SELECT 1;' -o text
```

Replace the query after `-c`. The script needs `curl`, `jq`, and `python3`. The Render CLI needs `psql` from `libpq` on `PATH`. Do not run it while a staging workflow runs, because a Render allow list update replaces the whole list.

## Production web routing

Production web is the DNS-only CNAME `app.useorbit.org` to `orbit-web-3qmv.onrender.com`.

Run `terraform -chdir=infra init -backend=false -input=false`, then `npm test --prefix infra`. The tests use mocked plans.

## API release admission

Release API needs completed successful runs of `API Tests` (`.github/workflows/test.yml`) and `Guards` (`.github/workflows/guards.yml`). Each run must come from a `push` or `workflow_dispatch` event on `main`, at exactly the selected SHA. When a qualifying run is still queued or in progress, admission waits for it, up to 30 minutes, and it fails at once for a run that ended without success. A commit that a bot merged can have no push CI. In that case, confirm that `main` still points to the commit and dispatch both workflows:

```sh
gh workflow run test.yml --ref main --repo orbit-habits/orbit-api
gh workflow run guards.yml --ref main --repo orbit-habits/orbit-api
```

Wait until both runs succeed at the selected SHA. Then run Release API again. If `main` moved on, select the new commit.

The staging smoke signs in with a dedicated account, reads `/api/config` and the habit count, and creates and deletes a throwaway task. The workflow records the status `api-staging-smoke` only after the health, image, and smoke checks pass. `force_unstaged` needs `override_reason` and does not bypass CI or the export gate.

Set the GitHub secrets `SMOKE_TEST_EMAIL`, `SMOKE_TEST_CODE`, and `SMOKE_BOT_BYPASS` in the environments `staging` and `production`.

For a release with a migration, set the variable `RENDER_PRODUCTION_POSTGRES_ID` in the GitHub environment `production`. Admission compares the migrations of the latest successful trusted production deployment with the selected SHA. When a migration changed, it creates a fresh Render export and waits for a new export ID with a download URL. No database ID, an unavailable export, or no deployment baseline blocks the release.

## Stripe webhook endpoint version

The webhook handler refuses each event whose API version is outside the major release of the pinned `Stripe.net` (`StripeConfiguration.ApiVersion`). Stripe fixes the version of an endpoint when you create it, so the endpoint does not follow a package update. `/health/stripe` lists the versions of the enabled endpoints for `/api/subscriptions/webhook` and the library version.

Before the production deploy, Release API compares the library version of staging at the selected SHA with the production endpoint versions. `force_unstaged` skips this check. After each deploy, it checks the environment against its own endpoints. The staging deployment record waits for the staging check.

Before you release a `Stripe.net` update that changes the major release, change the endpoint version in each environment. Production uses Stripe live mode and `orbit-api`. Staging uses Stripe test mode and `orbit-api-staging`. Do these steps in order:

1. In the Stripe Dashboard, in the mode of the environment, open **Developers > Webhooks**. Add an endpoint at the new version with the same URL. It must deliver `checkout.session.completed`, `invoice.paid`, `invoice.payment_failed`, `customer.subscription.deleted`, and `customer.subscription.updated`. Keep the old endpoint enabled.
2. Write the signing secret of the new endpoint to the SecureString `/orbit/<environment>/api/Stripe__WebhookSecret`.
3. Apply a reviewed plan targeted only to the API environment group of the environment. Its only change must be the masked `Stripe__WebhookSecret`. Confirm in Render that no service override exists.
4. Run **Actions > Release API** from `main` for the environment, directly after step 3. The API reads the secret only at process start, so until then the signature check can refuse events.
5. Confirm that the check after the deploy passes and that the next event of the new endpoint gets a 2xx in **Developers > Webhooks**. Then disable the old endpoint.

## Store-review sign-in

Google Play and App Store review sign in to production with a dedicated account that has no mailbox and no personal data. Production reads its address from `/orbit/production/api/REVIEW_ACCOUNT_EMAIL` and its code from `/orbit/production/api/REVIEW_ACCOUNT_CODE`. Only the production API group receives them.

When the address matches and the code is exactly six ASCII digits, send-code seeds that code and queues no email. For the same pair, SES skips each message to the address, so nothing bounces. A value that is absent or malformed seeds nothing, and the address receives a normal emailed code.

After you change a parameter, apply a plan targeted to `render_env_group.production_api`. Then update the login details in the store consoles.

## Migration lock budget

The migration lock gate checks each compiled migration after the applied baseline in `.github/migration-locks.json`. These rules apply:

- Create an index on a table that already exists concurrently, with transaction suppression.
- Drop an index with a raw `DROP INDEX CONCURRENTLY` and `suppressTransaction: true`, never a fluent drop.
- Run a backfill in bounded primary-key ranges, one suppressed SQL operation for each batch.
- Add a foreign key or a check as `NOT VALID`. Validate it in a separate suppressed operation.
- Set a `lock_timeout` of at most five seconds before you alter a table that already exists.
- Add a validated not-null check before a required column.
- Do not rewrite a type. Add a length check without validation instead.
- Give procedural and dynamic SQL reviewed evidence.

An exception for one migration names the rule, the measured row count, the expected lock time in milliseconds, the review URL, and the reason. It lives in the same policy file. A higher applied baseline is not an exception.

## Production plan monitor

The production plan workflow runs daily and on manual dispatch from `main`. Its environment `render-operations` assumes the role `orbit-production-plan`. It refreshes only the guarded services, the API environment group and the Turnstile widget, and never applies. It publishes no plan and no state.

The job fails on a guarded change or drift, on a different sender, and on a shutdown delay other than 300 seconds. A configuration change needs a reviewed targeted apply first. Each release deploys a digest outside Terraform, so the checker accepts a web service drift only on `runtime_source.image.digest` and `runtime_source.image.tag`.

Apply `aws_iam_role.production_plan` and `aws_iam_role_policy.production_plan` with targets before the workflow can assume the role.

The environment `render-operations` needs the secrets `RENDER_API_KEY`, `CLOUDFLARE_READ_ONLY_API_TOKEN` (read-only scopes), and `PRODUCTION_PLAN_TFVARS`. The last one is a JSON object with the reviewed Terraform inputs, the four digest variables, and the non-empty `production_postgres_ip_allow_list`. A pull request never receives these credentials.

## Landing content security policy

Both static sites send a Terraform CSP header that enforces the policy. The variable `staging_landing_csp_report_only` in `infra/landing-csp.tf` switches the staging site to the report-only header. `infra/landing-csp.tf` hashes the inline font styles and the exact style attributes. A data block such as `application/ld+json` needs no hash. `infra/fixtures/landing-inline-blocks.json` holds the bytes of the hashes. Compute the hashes again when the inline bytes change. Never add `unsafe-inline`.
