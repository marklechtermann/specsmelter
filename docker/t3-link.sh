#!/bin/sh
# Prints a link that opens T3 Code in a browser on the host. It works once, for one hour.
set -eu
t3 auth pairing create --ttl 1h --label testenv --base-url "http://localhost:${T3_PORT:-3773}" | grep -oE 'http://[^ ]+' | head -n 1 | grep .
