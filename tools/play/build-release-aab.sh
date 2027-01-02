#!/usr/bin/env bash
# Build the signed release AAB for Play upload.
#
# Wraps the two things that are easy to get wrong by hand:
#
#   1. AndroidSdkDirectory must be passed explicitly. Neither ANDROID_HOME nor
#      ANDROID_SDK_ROOT is exported on the build box, so omitting it fails with
#      XA5300 before signing is even attempted.
#   2. Without a keystore the SDK silently signs with a throwaway debug key
#      (CN=Android Debug). Uploading that as the FIRST bundle would permanently
#      set Play's upload certificate to a machine-local key that is not backed
#      up anywhere. This script refuses to produce an unsigned/debug build.
#
# The password is read from a file rather than taken as an argument, so it never
# lands in the process list or shell history.
set -euo pipefail

KEYSTORE="${DAQIFI_KEYSTORE:-$HOME/keystores/daqifi-upload.jks}"
PWFILE="${DAQIFI_KEYSTORE_PWFILE:-$HOME/keystores/.daqifi-upload.pw}"
SDK="${ANDROID_SDK_ROOT:-${ANDROID_HOME:-/home/user/android-sdk}}"
DOTNET="${DOTNET:-$HOME/.dotnet-linux/dotnet}"
PROJ="Daqifi.Avalonia.Android/Daqifi.Avalonia.Android.csproj"

[[ -f "$KEYSTORE" ]] || { echo "No keystore at $KEYSTORE" >&2; exit 1; }
[[ -f "$PWFILE"   ]] || { echo "No password file at $PWFILE" >&2; exit 1; }
[[ -d "$SDK"      ]] || { echo "No Android SDK at $SDK" >&2; exit 1; }

# Refuse a tree that is not the commit. The last line names HEAD as the code of this bundle, and
# tools/play/README.md records that against the versionCode. With changes in the tree that record is
# wrong, and nothing on Play shows it. New files count only where the build reads them. Called
# again after the build, because an unlocked restore can write the lock files.
require_committed_tree() {
  local changes
  changes=$(git status --porcelain --untracked-files=no; git ls-files --others --exclude-standard -- \
    'Daqifi.Avalonia*' third_party 'Directory.*' 'nuget.config')
  if [[ -n "$changes" ]]; then
    echo "REFUSING: $1" >&2
    printf '%s\n' "$changes" >&2
    echo "Commit or remove these changes and run the script again." >&2
    exit 1
  fi
}
require_committed_tree "the working tree has changes that are in no commit."

export DAQIFI_KEYSTORE_PASS
DAQIFI_KEYSTORE_PASS="$(<"$PWFILE")"

# Marker for the freshness check below. Anything the build does not regenerate will be older
# than this. Removed via trap rather than a hand-placed rm: the script can exit at several points
# between here and the check (build failure, ambiguous bundle, bad certificate), and each early
# exit would otherwise leak a temp file.
STAMP=$(mktemp)
trap 'rm -f "$STAMP"' EXIT

"$DOTNET" build "$PROJ" -c Release -p:DaqifiPublishedBuild=true \
  -p:AndroidSdkDirectory="$SDK" \
  -p:AndroidSigningKeyStore="$KEYSTORE"
require_committed_tree "the build changed files, so the bundle does not match the commit."

# Require EXACTLY one signed bundle. `find … | head -1` picks by filesystem traversal order,
# so a stale artifact from an earlier build silently wins — and the thing selected here is what
# gets uploaded to Play. This is not hypothetical: during the first release both a stale
# `bin/Release/net10.0-android/` tree (from before the TFM was pinned) and an old debug-signed
# artifact sat alongside the real one, and `head -1` chose between them by luck.
mapfile -t AABS < <(find Daqifi.Avalonia.Android/bin/Release -name "*-Signed.aab" | sort)
if [[ ${#AABS[@]} -eq 0 ]]; then
  echo "Build finished but produced no signed .aab" >&2
  exit 1
fi
if [[ ${#AABS[@]} -gt 1 ]]; then
  echo "Refusing to guess: ${#AABS[@]} signed bundles under bin/Release —" >&2
  printf '  %s\n' "${AABS[@]}" >&2
  echo "Delete the stale ones (or 'dotnet clean') and re-run, so the upload is unambiguous." >&2
  exit 1
fi
AAB="${AABS[0]}"

# Refuse a stale artifact. The build succeeding does NOT guarantee it produced a new bundle — an
# up-to-date incremental build is a successful no-op, and the previous run's .aab is still sitting
# at the same path. Every other check here would pass on it: it is signed with the right key and
# there is exactly one. This is precisely how versionCode 1 nearly went to production carrying a
# 13-commit-old build, so the freshness of the thing being uploaded is checked, not assumed.
if [[ ! "$AAB" -nt "$STAMP" ]]; then
  echo "REFUSING: $AAB is older than this build — the build did not regenerate it." >&2
  echo "Run 'dotnet clean' (or delete bin/Release) and try again." >&2
  exit 1
fi

echo
echo "Artifact: $AAB"
# Fail rather than warn. This script exists to stop a debug-signed bundle reaching Play, where
# the first upload permanently fixes the upload certificate — a warning printed above a 300-line
# build log is not a control, it is a hope. Unreadable is also a failure: if the certificate
# cannot be checked, the one guarantee this script offers has not been established.
OWNER=$(unzip -p "$AAB" 'META-INF/*.RSA' 2>/dev/null | keytool -printcert 2>/dev/null | grep -m1 '^Owner:')
if [[ -z "$OWNER" ]]; then
  echo "Could not read the signing certificate from $AAB — refusing to vouch for it." >&2
  exit 1
fi
if [[ "$OWNER" == *"CN=Android Debug"* ]]; then
  echo "REFUSING: $AAB is DEBUG-signed ($OWNER)." >&2
  echo "Uploading it would permanently set Play's upload certificate to a throwaway key." >&2
  exit 1
fi
echo "Signing certificate: $OWNER"

# Print the versionCode. Play shows this number and not a commit, so it is the only identifier
# shared between what is built here and what appears on a track — say it out loud at build time
# rather than leaving the operator to infer it. Record it against the commit in
# tools/play/README.md after uploading.
# NOTE: a SINGLE -getProperty returns the bare value ("2"); it only emits JSON when several
# properties are requested. Parsing the JSON form here silently produced an empty string.
#
# stderr is NOT discarded, and a value that is not a plain integer is fatal. Printing
# "versionCode: unknown" and carrying on would defeat the entire reason this line exists — the
# number is the only identifier shared between this artifact and a Play track, and a release tool
# that shrugs when it cannot establish that is the same silent-degradation shape that let
# versionCode 1 drift 13 commits behind unnoticed.
VC=$("$DOTNET" msbuild "$PROJ" -getProperty:ApplicationVersion -p:AndroidSdkDirectory="$SDK" | tr -d '[:space:]')
if [[ ! "$VC" =~ ^[0-9]+$ ]]; then
  echo "Could not determine the versionCode (got '${VC}') — refusing to hand over an" >&2
  echo "artifact whose identity cannot be recorded." >&2
  exit 1
fi
echo "versionCode:         $VC"
echo "built from commit:   $(git rev-parse --short HEAD 2>/dev/null || echo unknown)"
