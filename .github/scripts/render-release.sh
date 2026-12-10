#!/usr/bin/env bash

# WHY: Render gives the reason of a refusal in the message field of the error body:
# https://api-docs.render.com/reference/create-deploy
render_reason() (
  reason=$(jq -r '.message // empty | gsub("[\r\n]+"; " ")' "$1" 2>/dev/null) || reason=''
  echo "${reason:-no message}"
)

render_request() (
  set -euo pipefail
  local method=$1 url=$2 response_file http_status attempt
  shift 2
  response_file=$(mktemp)
  trap 'rm -f "$response_file"' EXIT
  for attempt in {1..4}; do
    # https://curl.se/docs/manpage.html#--retry-all-errors requires omitting --fail to avoid retrying permanent HTTP errors.
    # https://github.com/curl/curl/blob/curl-8_7_1/src/tool_operate.c bounds Retry-After by --retry-max-time.
    http_status=$(curl --silent --show-error --retry 3 --retry-all-errors \
      --retry-delay 2 --retry-max-time 60 --connect-timeout 10 --max-time 30 \
      --output "$response_file" --write-out '%{http_code}' \
      --request "$method" "$url" \
      --header "Authorization: Bearer $RENDER_API_KEY" "$@") || return "$?"
    case "$http_status" in
      2??) cat "$response_file"; return 0 ;;
      5??)
        case "$http_status" in
          500|502|503|504) break ;;
        esac
        if [ "$attempt" -lt 4 ]; then
          sleep 2
          continue
        fi ;;
    esac
    break
  done
  echo "::error::Render $method $url answered HTTP $http_status: $(render_reason "$response_file")" >&2
  return 22
)

verify_image_source() (
  set -euo pipefail
  if [ "$(git -C release-source rev-parse HEAD)" != "$COMMIT_SHA" ]; then
    echo '::error::Image checkout does not match the selected release SHA'
    exit 1
  fi
  if ! git -C release-source merge-base --is-ancestor "$COMMIT_SHA" "refs/remotes/origin/$RELEASE_BRANCH"; then
    echo "::error::The selected release SHA is not reachable from $RELEASE_BRANCH"
    exit 1
  fi
)

# WHY: Render deploys only from the image repository that the service holds, and a repository transfer changes the owner:
# https://api-docs.render.com/reference/create-deploy. An update of that source starts no deploy:
# https://api-docs.render.com/reference/update-service
render_follow_image_owner() (
  set -euo pipefail
  image_url=$1
  pushed=${image_url%@*}
  service_url="https://api.render.com/v1/services/$RENDER_SERVICE_ID"
  service=$(render_request GET "$service_url")
  configured=$(jq -r '.imagePath // ""' <<< "$service")
  configured=${configured%@*}
  configured=${configured%:*}
  if [ "$configured" = "$pushed" ] || [[ ! "$configured" =~ ^ghcr\.io/[a-z0-9-]+/orbit-api$ ]]; then
    exit 0
  fi
  echo "::notice::Render service $RENDER_SERVICE_ID pulls $configured; switching it to $pushed"
  payload=$(jq -c --arg image "$image_url" '{image: ({ownerId, imagePath: $image}
    + (if .registryCredential then {registryCredentialId: .registryCredential.id} else {} end))}' <<< "$service")
  if ! render_request PATCH "$service_url" --header 'Content-Type: application/json' --data "$payload" > /dev/null; then
    echo "::error::Render refused the image source $pushed. Render needs a public package or a registry credential that can pull it"
    exit 1
  fi
)

# WHY: GHCR creates a package as private and keeps that visibility, even for a package that a public repository publishes:
# https://docs.github.com/en/packages/learn-github-packages/configuring-a-packages-access-control-and-visibility
# Render pulls the image with no credential, and GHCR gives an anonymous pull token only for a public package:
# https://distribution.github.io/distribution/spec/auth/token/
render_require_public_image() (
  set -euo pipefail
  image_url=$1
  repository=${image_url#ghcr.io/}
  repository=${repository%@*}
  reference=${image_url#*@}
  token_response=$(curl --silent --connect-timeout 10 --max-time 30 --retry 3 --retry-delay 2 \
    "https://ghcr.io/token?scope=repository:$repository:pull") || token_response=''
  token=$(jq -r '.token // empty' <<< "$token_response" 2>/dev/null) || token=''
  if [ -z "$token" ]; then
    refusal=$(jq -r '.errors[0].code // empty' <<< "$token_response" 2>/dev/null) || refusal=''
    echo "::error::Anonymous pull of $image_url failed (GHCR gave no anonymous token: ${refusal:-no answer}). Render pulls with no credential. Change the visibility of the package $repository to Public in its package settings, then rerun this job"
    exit 1
  fi
  status=$(curl --silent --head --connect-timeout 10 --max-time 30 --retry 3 --retry-delay 2 \
    --output /dev/null --write-out '%{http_code}' \
    --header "Authorization: Bearer $token" \
    --header 'Accept: application/vnd.oci.image.index.v1+json, application/vnd.oci.image.manifest.v1+json' \
    "https://ghcr.io/v2/$repository/manifests/$reference") || status=000
  if [ "$status" != 200 ]; then
    echo "::error::Anonymous pull of $image_url failed (HTTP $status). Render pulls with no credential. Change the visibility of the package $repository to Public in its package settings, then rerun this job"
    exit 1
  fi
)

render_deploy() (
  set -euo pipefail
  service_name=$1
  image_url="ghcr.io/${IMAGE_OWNER:?IMAGE_OWNER must hold the lowercase repository owner}/orbit-api@$IMAGE_DIGEST"
  render_require_public_image "$image_url"
  render_follow_image_owner "$image_url"
  payload=$(jq -cn --arg image "$image_url" '{imageUrl: $image}')
  response_file=$(mktemp)
  trap 'rm -f "$response_file"' EXIT
  if ! http_status=$(curl --silent --show-error --connect-timeout 10 --max-time 30 \
    --output "$response_file" --write-out '%{http_code}' \
    --request POST "https://api.render.com/v1/services/$RENDER_SERVICE_ID/deploys" \
    --header "Authorization: Bearer $RENDER_API_KEY" \
    --header 'Content-Type: application/json' --data "$payload"); then
    echo "::error::Render deploy acceptance is unknown for $image_url; check service deploys before rerunning"
    exit 1
  fi
  case "$http_status" in
    201) ;;
    202)
      echo '::error::Render queued the deploy without a deploy ID; rerun once the service is idle'
      exit 1 ;;
    400)
      echo "::error::Render rejected imageUrl: $(render_reason "$response_file"). If $service_name is not image-backed yet, the coordinator must switch its source to the published GHCR image through the Render API, refresh Terraform state, then rerun"
      exit 1 ;;
    *)
      echo "::error::Render answered HTTP $http_status: $(render_reason "$response_file"); check service deploys before rerunning"
      exit 1 ;;
  esac
  if ! deploy_id=$(jq -er --arg image "$image_url" \
    'select(.image.ref == $image) | .id | select(type == "string" and length > 0)' < "$response_file"); then
    echo '::error::Render HTTP 201 did not identify a deploy of the requested image; check service deploys before rerunning'
    exit 1
  fi
  log_url="https://dashboard.render.com/web/$RENDER_SERVICE_ID/deploys/$deploy_id"
  echo "log_url=$log_url" >> "$GITHUB_OUTPUT"
  echo "Render deploy: $log_url"

  for attempt in {1..60}; do
    response=$(render_request GET "https://api.render.com/v1/services/$RENDER_SERVICE_ID/deploys/$deploy_id")
    status=$(jq -er '.status' <<< "$response")
    echo "Render deploy status: $status (poll $attempt)"
    case "$status" in
      live) exit 0 ;;
      build_failed|pre_deploy_failed|update_failed|canceled|deactivated)
        echo "::error::Render deploy $deploy_id ended with $status. Logs: $log_url"
        exit 1 ;;
      created|queued|build_in_progress|pre_deploy_in_progress|update_in_progress)
        sleep 15 ;;
      *)
        echo "::error::Render deploy $deploy_id returned unknown status $status. Logs: $log_url"
        exit 1 ;;
    esac
  done
  echo "::error::Render deploy $deploy_id timed out. Logs: $log_url"
  exit 1
)
