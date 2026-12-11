import {
  to = render_web_service.production_api
  id = "srv-d6tc2isr85hc739bf75g"
}

resource "render_web_service" "production_api" {
  environment_id = render_project.orbit.environments["Production"].id
  name           = "orbit-api"
  # https://github.com/thomasluizon/orbit-tickets/issues/1956: the account event bus requires one API instance.
  num_instances              = 1
  plan                       = "starter"
  region                     = "ohio"
  health_check_path          = "/health"
  max_shutdown_delay_seconds = 300
  env_vars                   = { ORBIT_TERRAFORM_ENV_GROUP = { value = "production-api" } }
  custom_domains             = [{ name = "api.useorbit.org" }]

  lifecycle {
    postcondition {
      condition     = self.num_instances == 1 && self.autoscaling == null
      error_message = "The production API requires one instance until the account event bus has a shared backplane."
    }
    ignore_changes = [env_vars, runtime_source.image.digest]
  }

  runtime_source = {
    image = {
      image_url = "ghcr.io/${var.ghcr_owner}/orbit-api"
      digest    = var.production_api_digest
    }
  }
}

resource "render_postgres" "production" {
  environment_id            = render_project.orbit.environments["Production"].id
  name                      = "orbit-production"
  database_name             = "orbit_production"
  database_user             = "orbit_production"
  ip_allow_list             = var.production_postgres_ip_allow_list
  plan                      = "basic_1gb"
  region                    = "ohio"
  version                   = "17"
  high_availability_enabled = false

  lifecycle {
    ignore_changes = [database_name, database_user, ip_allow_list]
    precondition {
      condition     = length(var.production_postgres_ip_allow_list) > 0
      error_message = "Production Postgres requires a non-empty operator IP allow-list."
    }
  }
}

resource "render_web_service" "production_web" {
  max_shutdown_delay_seconds = 300
  environment_id             = render_project.orbit.environments["Production"].id
  name                       = "orbit-web"
  env_vars                   = { ORBIT_TERRAFORM_ENV_GROUP = { value = "production-web" } }
  plan                       = "0.5c-512mb"
  region                     = "ohio"
  health_check_path          = var.web_health_check_path
  custom_domains             = length(var.web_custom_domains) > 0 ? [for domain in var.web_custom_domains : { name = domain }] : null

  lifecycle {
    ignore_changes = [env_vars, runtime_source.image.digest]
  }

  runtime_source = {
    image = {
      image_url = "ghcr.io/${var.ghcr_owner}/orbit-web"
      digest    = var.production_web_digest
    }
  }
}

resource "render_static_site" "landing" {
  environment_id = render_project.orbit.environments["Production"].id
  name           = "orbit-landing"
  repo_url       = "https://github.com/orbit-habits/orbit-landing-page"
  branch         = "main"
  build_command  = "npm ci && npm run build"
  publish_path   = "dist"
  auto_deploy    = false
  custom_domains = length(var.landing_custom_domains) > 0 ? [for domain in var.landing_custom_domains : { name = domain }] : null

  env_vars = {
    PUBLIC_TURNSTILE_SITE_KEY = { value = cloudflare_turnstile_widget.orbit.sitekey }
  }

  headers = [
    { path = "/*", name = "Content-Security-Policy", value = local.landing_csp.production },
    { path = "/", name = "Link", value = "<https://useorbit.org/>; rel=\"canonical\"" },
    { path = "/*", name = "X-Content-Type-Options", value = "nosniff" },
    { path = "/*", name = "X-Frame-Options", value = "DENY" },
    { path = "/*", name = "Referrer-Policy", value = "strict-origin-when-cross-origin" },
    { path = "/*", name = "Permissions-Policy", value = "camera=(), microphone=(), geolocation=()" },
    { path = "/*", name = "Strict-Transport-Security", value = "max-age=63072000; includeSubDomains; preload" },
    { path = "/*", name = "Cache-Control", value = "public, max-age=0, must-revalidate" },
    { path = "/_astro/*", name = "Cache-Control", value = "public, max-age=31536000, immutable" },
  ]

  routes = [
    { source = "/relay/static/*", destination = "https://us-assets.i.posthog.com/static/*", type = "rewrite" },
    { source = "/relay/array/*", destination = "https://us-assets.i.posthog.com/array/*", type = "rewrite" },
    { source = "/relay/*", destination = "https://us.i.posthog.com/*", type = "rewrite" },
  ]
}

resource "render_env_group_link" "production_api" {
  env_group_id = render_env_group.production_api.id
  service_ids  = [render_web_service.production_api.id]
}

resource "render_env_group_link" "production_web" {
  env_group_id = render_env_group.production_web.id
  service_ids  = [render_web_service.production_web.id]
}
