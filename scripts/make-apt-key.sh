#!/usr/bin/env bash
# Run once by the repository's owner: makes the key that signs Printly's apt source.
#   - the private half goes to GitHub as the repository secret APT_SIGNING_KEY, with a backup in your home folder
#   - the public half goes into Printly.Linux/packaging, to be committed
# Needs gpg and a signed-in gh. On Windows, run it in Git Bash, which includes gpg.
set -euo pipefail
cd "$(dirname "$0")/.."
repo=cyberbuzzytb/Printly
public=Printly.Linux/packaging/printly-archive-keyring.asc
backup="$HOME/printly-apt-signing-key-KEEP-PRIVATE.asc"

# A new key would lock out every computer that trusts the old one.
[ ! -e "$public" ] || { echo "$public already exists, so the key was already made." >&2; exit 1; }
[ ! -e "$backup" ] || { echo "$backup already exists. Move it away first." >&2; exit 1; }
gh auth status >/dev/null 2>&1 || { echo "Sign in to GitHub first: gh auth login" >&2; exit 1; }

GNUPGHOME=$(mktemp -d)
export GNUPGHOME
trap 'gpgconf --kill all; rm -rf "$GNUPGHOME"' EXIT
gpg --batch --quiet --passphrase '' --quick-generate-key 'Printly apt source (MiniTools.Team)' ed25519 sign never
(umask 077; gpg --batch --armor --export-secret-keys > "$backup")
gh secret set APT_SIGNING_KEY --repo "$repo" < "$backup"
gpg --batch --armor --export > "$public"

echo "Done. The key is saved on GitHub, with a backup at $backup"
echo "Keep that backup somewhere safe and never share it. Now commit and push $public"
