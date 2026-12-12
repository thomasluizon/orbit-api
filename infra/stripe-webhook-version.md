# Stripe webhook endpoint version

The webhook handler refuses each event whose API version is outside the major release of the pinned `Stripe.net` (`StripeConfiguration.ApiVersion`). Stripe fixes the version of an endpoint when you create it, so the endpoint does not follow a package update. `/health/stripe` lists the versions of the enabled endpoints for `/api/subscriptions/webhook` and the library version.

Release API reads `/health/stripe` three times. Before the production deploy, it compares the library version of staging at the selected SHA with the production endpoint versions. `force_unstaged` skips this check. After each deploy, it checks the environment against its own endpoints. The staging deployment record waits for the staging check. Each check polls the library side every 5 seconds for up to 180 seconds, until `/health/stripe` serves the released commit, because an old instance can still answer while Render switches. The check fails with the attempts, the elapsed time and the last commit when the budget ends.

Before you release a `Stripe.net` update that changes the major release, change the endpoint version in each environment. Production uses Stripe live mode and the service `orbit-api`. Staging uses Stripe test mode and the service `orbit-api-staging`. Do these steps in order:

1. In the Stripe Dashboard, in the mode of the environment, open **Developers > Webhooks**. Add an endpoint at the new version with the same URL. It must deliver `checkout.session.completed`, `invoice.paid`, `invoice.payment_failed`, `customer.subscription.deleted`, and `customer.subscription.updated`. Keep the old endpoint enabled.
2. Write the signing secret of the new endpoint to the SecureString `/orbit/<environment>/api/Stripe__WebhookSecret`.
3. Apply a reviewed plan targeted only to `render_env_group.production_api` or `render_env_group.staging_api`. Its only change must be the masked `Stripe__WebhookSecret`. Confirm in Render that no service override exists.
4. Run **Actions > Release API** from `main` for the environment, directly after step 3. The API reads the secret only at process start, so until then the signature check can refuse events.
5. Confirm that the check after the deploy passes and that the next event of the new endpoint gets a 2xx in **Developers > Webhooks**. Then disable the old endpoint.
