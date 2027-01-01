#!/usr/bin/env bash
# Ubuntu restricts user namespaces by default. Only the CEF fixtures on this
# ephemeral runner need permission to create their own sandbox namespaces.
set -euo pipefail
profile="$RUNNER_TEMP/cef-fixtures.apparmor"
if [[ ${1:-} == remove ]]; then
    if [[ -f "$profile" ]]; then sudo apparmor_parser -R "$profile"; fi
    exit 0
fi
if [[ $(cat /proc/sys/kernel/apparmor_restrict_unprivileged_userns 2>/dev/null || true) != 1 ]]; then
    exit 0
fi
case $(uname -m) in
  aarch64) rid=linux-arm64 ;;
  x86_64) rid=linux-x64 ;;
  *) exit 1 ;;
esac
work=$(mktemp -d "$RUNNER_TEMP/cef.XXXXXXXX")
echo "TMPDIR=$work" >> "$GITHUB_ENV"
cat > "$profile" <<EOF
abi <abi/4.0>,
include <tunables/global>
profile cef-package "$work/**/浏览器 发布/OffScreenConsumer" flags=(unconfined) {
  userns,
}
profile cef-package-helper "$work/**/浏览器 发布/Backend.Subprocess" flags=(unconfined) {
  userns,
}
profile cef-stability "$GITHUB_WORKSPACE/artifacts/$rid/integration/*/浏览器 发布/BrowserLifecycle" flags=(unconfined) {
  userns,
}
profile cef-stability-helper "$GITHUB_WORKSPACE/artifacts/$rid/integration/*/浏览器 发布/Backend.Subprocess" flags=(unconfined) {
  userns,
}
EOF
sudo apparmor_parser -r "$profile"
