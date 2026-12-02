mock_provider "aws" { override_during = plan }
mock_provider "render" { override_during = plan }
mock_provider "cloudflare" { override_during = plan }
mock_provider "random" { override_during = plan }
override_resource { target = render_project.orbit }
variables {
  production_api_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  staging_api_digest    = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  production_web_digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
  staging_web_digest    = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
}
run "github_org_verification_record_is_planned" {
  command = plan
  plan_options {
    target = [cloudflare_dns_record.existing["github_org_verification_txt"]]
  }
  assert {
    condition = alltrue([
      cloudflare_dns_record.existing["github_org_verification_txt"].name == "_gh-orbit-habits-o.useorbit.org",
      cloudflare_dns_record.existing["github_org_verification_txt"].type == "TXT",
      cloudflare_dns_record.existing["github_org_verification_txt"].content == "7f385c07bd",
      cloudflare_dns_record.existing["github_org_verification_txt"].proxied == false,
    ])
    error_message = "The GitHub organization verification TXT record must keep its exact name, type and content."
  }
}
