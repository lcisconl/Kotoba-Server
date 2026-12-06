#!/bin/sh
# Downloads, verifies and unpacks Kotoba's dictionaries and models on the NAS, and prepares the
# folders the containers write to. Idempotent.
# Runs inside a throwaway Alpine container, so the NAS only needs Docker:
#   docker run --rm -v "$PWD/data:/data" -v "$PWD/deploy/provision:/p:ro" alpine:3.21 sh /p/provision.sh /data
#   (add --optional to also fetch the 2.5 GB LLM model)
set -eu
DATA="${1:-/data}"
OPTIONAL=0
[ "${2:-}" = "--optional" ] && OPTIONAL=1
MANIFEST="$(dirname "$0")/manifest.json"

# The api and worker containers run as UID 1654 (not root), so the folders they write to must
# belong to that user. Done here because this script runs as root and before the first start.
writable="uploads keys audio cache ov-cache"
for d in $writable; do mkdir -p "$DATA/$d"; done
if (cd "$DATA" && chown -R 1654:1654 $writable); then
  echo "ok   writable folders ($writable) belong to UID 1654"
else
  echo "WARN could not give $writable to UID 1654 (run as root, or chown them on the host)"
fi
command -v jq >/dev/null 2>&1 || apk add --no-cache curl jq unzip tar coreutils >/dev/null

failed=""
count=$(jq '.files | length' "$MANIFEST")
i=0
while [ "$i" -lt "$count" ]; do
  f=$(jq -c ".files[$i]" "$MANIFEST"); i=$((i + 1))
  id=$(echo "$f" | jq -r .id)
  url=$(echo "$f" | jq -r .url)
  dest="$DATA/$(echo "$f" | jq -r .dest)"
  sha=$(echo "$f" | jq -r '.sha256 // empty')
  optional=$(echo "$f" | jq -r '.optional // false')
  etype=$(echo "$f" | jq -r '.extract.type // empty')
  eto="$DATA/$(echo "$f" | jq -r '.extract.to // empty')"
  if [ "$optional" = "true" ] && [ "$OPTIONAL" = "0" ]; then echo "skip (optional) $id"; continue; fi

  # Already extracted?
  if [ "$etype" = "zip-files" ]; then
    ok=1; for n in $(echo "$f" | jq -r '.extract.files[]'); do [ -f "$eto/$n" ] || ok=0; done
    [ "$ok" = "1" ] && { echo "ok   $id (extracted)"; continue; }
  elif [ "$etype" = "tgz-single" ] && [ -f "$eto" ]; then echo "ok   $id (extracted)"; continue; fi

  if [ -f "$dest" ] && { [ -z "$sha" ] || [ "$(sha256sum "$dest" | cut -d' ' -f1)" = "$sha" ]; }; then
    echo "ok   $id"
  else
    mkdir -p "$(dirname "$dest")"
    echo "get  $id"
    if ! curl -fL --retry 5 --retry-delay 5 -C - -o "$dest.part" "$url"; then failed="$failed $id"; continue; fi
    if [ -n "$sha" ] && [ "$(sha256sum "$dest.part" | cut -d' ' -f1)" != "$sha" ]; then
      echo "FAIL $id: sha256 mismatch"; rm -f "$dest.part"; failed="$failed $id"; continue
    fi
    mv "$dest.part" "$dest"
  fi

  case "$etype" in
    zip-files)
      mkdir -p "$eto"
      for n in $(echo "$f" | jq -r '.extract.files[]'); do
        entry=$(unzip -Z1 "$dest" | grep "/$n\$\|^$n\$" | head -n 1)
        [ -n "$entry" ] && unzip -p "$dest" "$entry" > "$eto/$n" && echo "  extract $entry"
      done
      [ "$(echo "$f" | jq -r '.deleteAfterExtract // false')" = "true" ] && rm -f "$dest" ;;
    tgz-single)
      tmp=$(mktemp -d); tar -xzf "$dest" -C "$tmp"
      mkdir -p "$(dirname "$eto")"; mv "$(find "$tmp" -type f -exec ls -S {} + | head -n 1)" "$eto"; rm -rf "$tmp" ;;
  esac
done

if [ -n "$failed" ]; then echo "Failed:$failed"; exit 1; fi
echo "All files present."
