locals {
  api_secret_keys = toset([
    "AI__ApiKey",
    "Apns__PrivateKey",
    "AppStore__PrivateKey",
    "AppleSignIn__PrivateKey",
    "Encryption__Key",
    "Firebase__CredentialsJson",
    "GooglePlay__ServiceAccountJson",
    "Google__ClientSecret",
    "Jwt__SecretKey",
    "Marketing__UnsubscribeSigningKey",
    "PostHog__ApiKey",
    "SMOKE_TEST_CODE",
    "SMOKE_TEST_EMAIL",
    "Sentry__Dsn",
    "Stripe__SecretKey",
    "Stripe__WebhookSecret",
    "Vapid__PrivateKey",
    "Waitlist__SigningKey",
    "Wns__ClientSecret",
  ])

  production_api_review_keys = toset([
    "REVIEW_ACCOUNT_CODE",
    "REVIEW_ACCOUNT_EMAIL",
  ])

  api_eval_secret_keys = {
    for environment, parameters in data.aws_ssm_parameters_by_path.onboarding_platform : environment => (
      contains(parameters.names, "/orbit/${environment}/api/AI__EvalApiKey")
      ? toset(["AI__EvalApiKey"]) : toset([])
    )
  }

  staging_api_billing_keys = toset([
    "Stripe__MonthlyPriceIdBrl",
    "Stripe__MonthlyPriceIdUsd",
    "Stripe__ProProductId",
    "Stripe__YearlyPriceIdBrl",
    "Stripe__YearlyPriceIdUsd",
  ])

  production_api_values = {
    AI__BaseUrl                         = "https://api.openai.com/v1"
    AI__EvalDailyBudgetUsd              = "0.50"
    AI__Model                           = "gpt-6-luna"
    AI__SubTaskModel                    = "gpt-6-luna"
    Apns__KeyId                         = "9UDC7DT49B"
    Apns__TeamId                        = "BD7JH468F7"
    Apns__Topic                         = "org.useorbit.app"
    Apns__UseSandbox                    = "false"
    Apns__SandboxFallback               = "false"
    AppStore__AppAppleId                = "6831372835"
    AppStore__BundleId                  = "org.useorbit.app"
    AppStore__IssuerId                  = "2a83c5e0-37ac-4e6b-b4ed-db0ed443d3dc"
    AppStore__KeyId                     = "2D28SBZ84U"
    AppStore__MonthlyProductId          = "orbit_pro_monthly"
    AppStore__YearlyProductId           = "orbit_pro_yearly"
    AppleSignIn__KeyId                  = "C5949L4PM4"
    AppleSignIn__McpRedirectUri         = "https://api.useorbit.org/oauth/apple/callback"
    AppleSignIn__NativeClientId         = "org.useorbit.app"
    AppleSignIn__RedirectUri            = "https://api.useorbit.org/api/auth/apple/callback"
    AppleSignIn__TeamId                 = "BD7JH468F7"
    AppleSignIn__WebClientId            = "org.useorbit.app.web"
    AppleSignIn__WebOrigin              = "https://app.useorbit.org"
    BotProtection__Enabled              = "true"
    ASPNETCORE_ENVIRONMENT              = "Production"
    Cors__AllowedOrigins__0             = "https://app.useorbit.org"
    Database__MigrateOnStartup          = "true"
    DesktopAuth__RedirectUri            = "org.useorbit.desktop://auth/callback"
    GooglePlay__MonthlyBasePlanId       = "monthly"
    GooglePlay__PackageName             = "org.useorbit.app"
    GooglePlay__ProductId               = "orbit_pro"
    GooglePlay__ReferralOfferId         = "referral10"
    GooglePlay__RtdnAudience            = "https://api.useorbit.org/api/subscriptions/play/rtdn"
    GooglePlay__RtdnServiceAccountEmail = "orbit-299@orbit-490614.iam.gserviceaccount.com"
    GooglePlay__YearlyBasePlanId        = "yearly"
    Google__AllowedRedirectUris__0      = "https://app.useorbit.org/auth-callback"
    Google__AllowedRedirectUris__1      = "https://api.useorbit.org/oauth/google/callback"
    Google__ClientId                    = "355604968359-tqco1o3l874mg7rvme91vniael7pn3tk.apps.googleusercontent.com"
    Jwt__Audience                       = "OrbitClient"
    Jwt__ExpiryHours                    = "0"
    Jwt__ExpiryMinutes                  = "15"
    Jwt__Issuer                         = "OrbitApi"
    Jwt__RefreshExpiryDays              = "90"
    Ses__Region                         = "us-east-2"
    Ses__FromEmail                      = "Orbit <contact@useorbit.org>"
    Ses__MarketingFromEmail             = "Orbit <news@updates.useorbit.org>"
    Ses__SupportEmail                   = "contact@useorbit.org"
    Ses__TransactionalConfigurationSet  = aws_sesv2_configuration_set.orbit["transactional"].configuration_set_name
    Ses__MarketingConfigurationSet      = aws_sesv2_configuration_set.orbit["marketing"].configuration_set_name
    Ses__TopicArn                       = aws_sns_topic.ses_events.arn
    Sentry__Environment                 = "production"
    Stripe__CancelUrl                   = "https://app.useorbit.org/upgrade"
    Stripe__MonthlyPriceIdBrl           = "price_1U59khGwWZvarDk3duqWRGu7"
    Stripe__MonthlyPriceIdUsd           = "price_1U59miGwWZvarDk3c7Jomocl"
    Stripe__ProProductId                = "prod_UBUPrTlZg8chuk"
    Stripe__SuccessUrl                  = "https://app.useorbit.org/upgrade?subscription=success"
    Stripe__YearlyPriceIdBrl            = "price_1U59lVGwWZvarDk3FBO8ci6L"
    Stripe__YearlyPriceIdUsd            = "price_1U59ncGwWZvarDk3Ydiw7jP7"
    Storage__S3__Bucket                 = aws_s3_bucket.uploads["production"].bucket
    Storage__S3__Region                 = "us-east-2"
    Storage__S3__PublicBaseUrl          = "https://api.useorbit.org"
    Vapid__PublicKey                    = "BCotrosa_VZSere_khAKbxMVRj-NZIuHs4lK4sep1Fv5N6fx8z-99q9-pDPeEs0GwKiwOwf44SiI4NN5XX-htow"
    Vapid__Subject                      = "mailto:hello@useorbit.org"
    Wns__ClientId                       = "d8d3802e-fed9-4d7e-a7b9-87fdfcf2d0db"
    Wns__TenantId                       = "d0a72506-23da-4004-afff-9c077a5b72a5"
  }

  staging_api_values = merge(local.production_api_values, {
    AI__ChatReasoningEffort            = "low"
    AI__EvalDailyBudgetUsd             = "1.20"
    Apns__SandboxFallback              = "true"
    Apns__Topic                        = "org.useorbit.app.staging"
    AppStore__AppAppleId               = "6831373752"
    AppStore__BundleId                 = "org.useorbit.app.staging"
    AppStore__MonthlyProductId         = "orbit_staging_pro_monthly"
    AppStore__YearlyProductId          = "orbit_staging_pro_yearly"
    AppleSignIn__KeyId                 = "498G5TUZ23"
    AppleSignIn__McpRedirectUri        = "https://api-staging.useorbit.org/oauth/apple/callback"
    AppleSignIn__NativeClientId        = "org.useorbit.app.staging"
    AppleSignIn__RedirectUri           = "https://api-staging.useorbit.org/api/auth/apple/callback"
    AppleSignIn__WebClientId           = "org.useorbit.app.staging.web"
    AppleSignIn__WebOrigin             = "https://app-staging.useorbit.org"
    Ses__TransactionalConfigurationSet = aws_sesv2_configuration_set.staging["transactional"].configuration_set_name
    Ses__MarketingConfigurationSet     = aws_sesv2_configuration_set.staging["marketing"].configuration_set_name
    Ses__TopicArn                      = aws_sns_topic.ses_events_staging.arn
    BotProtection__Enabled             = "true"
    ASPNETCORE_ENVIRONMENT             = "Staging"
    Database__MigrateOnStartup         = "true"
    DesktopAuth__RedirectUri           = "org.useorbit.desktop.staging://auth/callback"
    Cors__AllowedOrigins__0            = "https://app-staging.useorbit.org"
    Cors__AllowedOrigins__1            = "https://staging.useorbit.org"
    Cors__LandingOrigins__2            = "https://orbit-landing-staging.onrender.com"
    Frontend__BaseUrl                  = "https://app-staging.useorbit.org"
    GooglePlay__PackageName            = "org.useorbit.app.staging"
    GooglePlay__RtdnAudience           = "https://api-staging.useorbit.org/api/subscriptions/play/rtdn"
    Google__AllowedRedirectUris__0     = "https://app-staging.useorbit.org/auth-callback"
    Google__AllowedRedirectUris__1     = "https://app.useorbit.org/auth-callback"
    Google__AllowedRedirectUris__2     = "https://staging.useorbit.org/auth-callback"
    Google__AllowedRedirectUris__3     = "https://api-staging.useorbit.org/oauth/google/callback"
    Marketing__ApiBaseUrl              = "https://api-staging.useorbit.org"
    Sentry__Environment                = "staging"
    Stripe__CancelUrl                  = "https://app-staging.useorbit.org/upgrade"
    Stripe__SuccessUrl                 = "https://app-staging.useorbit.org/upgrade?subscription=success"
    Storage__S3__Bucket                = aws_s3_bucket.uploads["staging"].bucket
    Storage__S3__PublicBaseUrl         = "https://api-staging.useorbit.org"
    Waitlist__ApiBaseUrl               = "https://api-staging.useorbit.org"
  })

  production_web_values = {
    API_BASE                   = "https://api.useorbit.org"
    NEXT_PUBLIC_EVENT_API_BASE = "https://api.useorbit.org"
    NEXT_PUBLIC_SITE_URL       = "https://app.useorbit.org"
    NODE_ENV                   = "production"
  }

  staging_web_values = {
    API_BASE                   = "https://api-staging.useorbit.org"
    NEXT_PUBLIC_EVENT_API_BASE = "https://api-staging.useorbit.org"
    NEXT_PUBLIC_SITE_URL       = "https://app-staging.useorbit.org"
    NODE_ENV                   = "production"
  }

  production_db_host = regex("@([^:/]+)", render_postgres.production.connection_info.internal_connection_string)[0]
  production_db_name = regex("^[^:]+://[^/]+/([^/?]+)", render_postgres.production.connection_info.internal_connection_string)[0]

  production_render_npgsql = "Host=${local.production_db_host};Port=5432;Database=${local.production_db_name};Username=${render_postgres.production.database_user};Password=\"${replace(render_postgres.production.connection_info.password, "\"", "\"\"")}\""

  production_api_database_values = {
    for key in local.database_keys : key => local.production_render_npgsql
  }

  database_keys = toset([
    "ConnectionStrings__DefaultConnection",
    "ConnectionStrings__SessionConnection",
  ])
}

data "aws_ssm_parameter" "production_api" {
  for_each = setunion(local.api_secret_keys, local.api_eval_secret_keys["production"], local.production_api_review_keys)
  name     = "/orbit/production/api/${each.key}"
}

data "aws_ssm_parameter" "staging_api" {
  for_each = setunion(local.api_secret_keys, local.api_eval_secret_keys["staging"], toset(["TEST_ACCOUNTS"]))
  name     = "/orbit/staging/api/${each.key}"
}

data "aws_ssm_parameter" "staging_api_billing" {
  for_each = local.staging_api_billing_keys
  name     = "/orbit/staging/api/${each.key}"
}

data "aws_ssm_parameter" "production_api_eval_account_ids" {
  name = "/orbit/production/api/StagingEval__AccountIds"
}

data "aws_ssm_parameter" "staging_api_eval_account_ids" {
  name = "/orbit/staging/api/StagingEval__AccountIds"
}

data "aws_ssm_parameter" "production_web_sentry" {
  name = "/orbit/production/web/SENTRY_DSN"
}

data "aws_ssm_parameter" "staging_web_sentry" {
  name = "/orbit/staging/web/SENTRY_DSN"
}

resource "random_password" "bff_forwarding_secret" {
  for_each = toset(["production", "staging"])

  length  = 64
  special = false
}

resource "aws_ssm_parameter" "bff_forwarding_secret" {
  for_each = random_password.bff_forwarding_secret

  name  = "/orbit/${each.key}/api/Auth__BffForwardingSecret"
  type  = "SecureString"
  value = each.value.result
}

resource "random_password" "smoke_bypass_secret" {
  for_each = toset(["production", "staging"])

  length  = 64
  special = false
}

resource "aws_ssm_parameter" "smoke_bypass_secret" {
  for_each = random_password.smoke_bypass_secret

  name  = "/orbit/${each.key}/api/BotProtection__SmokeBypassSecret"
  type  = "SecureString"
  value = each.value.result
}

resource "render_env_group" "production_api" {
  name = "orbit-production-api"
  env_vars = merge(
    { for key, value in local.production_api_values : key => { value = value } },
    { for key, parameter in data.aws_ssm_parameter.production_api : key => { value = parameter.value } },
    { for key, value in local.production_api_database_values : key => { value = value } },
    { StagingEval__AccountIds = { value = data.aws_ssm_parameter.production_api_eval_account_ids.value } },
    {
      Storage__S3__AccessKeyId     = { value = aws_ssm_parameter.uploads_access_key_id["production"].value }
      Storage__S3__SecretAccessKey = { value = aws_ssm_parameter.uploads_secret_access_key["production"].value }
    },
    { BotProtection__SecretKey = { value = aws_ssm_parameter.turnstile_secret["production"].value } },
    { BotProtection__SiteKey = { value = cloudflare_turnstile_widget.orbit.sitekey } },
    { BotProtection__SmokeBypassSecret = { value = aws_ssm_parameter.smoke_bypass_secret["production"].value } },
    { for key, value in local.onboarding_api_values["production"] : key => { value = value } },
    { for key, value in local.bot_protection_api_values["production"] : key => { value = value } },
    { OnboardingSecurity__SigningSecret = { value = aws_ssm_parameter.onboarding_signing_secret_production.value } },
    { Auth__BffForwardingSecret = { value = aws_ssm_parameter.bff_forwarding_secret["production"].value } },
    { Ses__AccessKeyId = { value = aws_ssm_parameter.api_ses_access_key_id["production"].value } },
    { Ses__SecretAccessKey = { value = aws_ssm_parameter.api_ses_secret_access_key["production"].value } },
  )
}

resource "render_env_group" "staging_api" {
  name = "orbit-staging-api"
  env_vars = merge(
    { for key, value in local.staging_api_values : key => { value = value } },
    { for key, parameter in data.aws_ssm_parameter.staging_api : key => { value = parameter.value } },
    { for key in local.staging_api_billing_keys : key => { value = data.aws_ssm_parameter.staging_api_billing[key].value } },
    { StagingEval__AccountIds = { value = data.aws_ssm_parameter.staging_api_eval_account_ids.value } },
    {
      Storage__S3__AccessKeyId     = { value = aws_ssm_parameter.uploads_access_key_id["staging"].value }
      Storage__S3__SecretAccessKey = { value = aws_ssm_parameter.uploads_secret_access_key["staging"].value }
    },
    { BotProtection__SecretKey = { value = aws_ssm_parameter.turnstile_secret["staging"].value } },
    { BotProtection__SiteKey = { value = cloudflare_turnstile_widget.orbit.sitekey } },
    { BotProtection__SmokeBypassSecret = { value = aws_ssm_parameter.smoke_bypass_secret["staging"].value } },
    { for key, value in local.onboarding_api_values["staging"] : key => { value = value } },
    { for key, value in local.bot_protection_api_values["staging"] : key => { value = value } },
    { OnboardingSecurity__SigningSecret = { value = aws_ssm_parameter.onboarding_signing_secret_staging.value } },
    { Auth__BffForwardingSecret = { value = aws_ssm_parameter.bff_forwarding_secret["staging"].value } },
    { Ses__AccessKeyId = { value = aws_ssm_parameter.api_ses_access_key_id["staging"].value } },
    { Ses__SecretAccessKey = { value = aws_ssm_parameter.api_ses_secret_access_key["staging"].value } },
  )
}

resource "render_env_group" "production_web" {
  name = "orbit-production-web"
  env_vars = merge(
    { for key, value in local.production_web_values : key => { value = value } },
    { SENTRY_DSN = { value = data.aws_ssm_parameter.production_web_sentry.value } },
    { BFF_FORWARDING_SECRET = { value = aws_ssm_parameter.bff_forwarding_secret["production"].value } },
  )
}

resource "render_env_group" "staging_web" {
  name = "orbit-staging-web"
  env_vars = merge(
    { for key, value in local.staging_web_values : key => { value = value } },
    { SENTRY_DSN = { value = data.aws_ssm_parameter.staging_web_sentry.value } },
    { BFF_FORWARDING_SECRET = { value = aws_ssm_parameter.bff_forwarding_secret["staging"].value } },
  )
}
