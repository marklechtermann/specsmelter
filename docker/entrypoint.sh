#!/usr/bin/env bash
# Starts T3 Code and SpecSmelter. If one of them ends, the container ends.
set -euo pipefail

say() { echo "testenv: $*"; }

config="$(specsmelter config path | tail -n 1)"
if [ ! -f "$config" ]; then
    mkdir -p "$(dirname "$config")"
    cp /opt/testenv/config.yaml "$config"
    say "wrote $config"
fi

install -m 600 /opt/testenv/claude.json "$HOME/.claude.json"
if [ ! -r "$HOME/.claude/.credentials.json" ]; then
    say "WARNING: no readable Claude Code login in ~/.claude. Log in on your machine with 'claude', and set HOST_UID in docker/.env if your user id is not 1000."
fi

# T3 Code would fetch the remote before it makes a worktree. It has no login for that, and must not get
# one, because the agents would have it too. SpecSmelter fetches before every run, so T3 Code can use that.
node - "$HOME/.t3/userdata/settings.json" <<'EOF'
const fs = require('fs'), path = require('path'), file = process.argv[2];
const settings = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : {};
settings.newWorktreesStartFromOrigin = false;
fs.mkdirSync(path.dirname(file), { recursive: true });
fs.writeFileSync(file, JSON.stringify(settings, null, 2) + '\n', { mode: 0o600 });
EOF

# Agents inherit the environment of T3 Code, so it must not hold the tokens of SpecSmelter.
env -u SPECSMELTER_GITHUB_TOKEN -u GH_TOKEN -u GITHUB_TOKEN -u SPECSMELTER_AZDO_PAT -u AZURE_DEVOPS_EXT_PAT \
    t3 serve --host 0.0.0.0 --port 3773 "$HOME" > "$HOME/t3.log" 2>&1 &
t3=$!

for _ in $(seq 60); do
    curl --silent --output /dev/null http://127.0.0.1:3773/ && break
    if ! kill -0 "$t3" 2>/dev/null; then
        say "T3 Code did not start:"
        tail -n 30 "$HOME/t3.log"
        exit 1
    fi
    sleep 0.5
done

if [ -n "${TEST_REPOSITORY:-}" ] && ! grep -qF "$TEST_REPOSITORY" "$config"; then
    say "adding $TEST_REPOSITORY"
    specsmelter add "$TEST_REPOSITORY" || say "WARNING: the repository was not added, see above. Repair the cause, then restart the container."
fi

# Right after its start, T3 Code answers on the web before it takes new projects, so try again.
# It refuses a project that it already has, so look first.
add_to_t3() {
    for _ in $(seq 10); do
        t3 thread list --project "$1" --json > /dev/null 2>&1 && return
        t3 project add "$1" > "$HOME/t3-project.log" 2>&1 && return
        sleep 1
    done
    return 1
}

# Make the clones easy to find: in ~/repos and as projects in T3 Code.
clones="$HOME/.local/state/specsmelter/repos"
mkdir -p "$clones"
[ -e "$HOME/repos" ] || ln -s "$clones" "$HOME/repos"
repositories=""
for clone in "$clones"/*/; do
    [ -d "$clone/.git" ] || continue
    clone="${clone%/}"
    name="$(basename "$clone")"
    repositories+="${repositories:+$'\n'}   Repository   ~/repos/$name"
    add_to_t3 "$clone" || say "WARNING: could not add $name to T3 Code, see $HOME/t3-project.log."
    if [ -z "$(git -C "$clone" for-each-ref --count=1 refs/remotes/origin)" ]; then
        say "WARNING: $name had no commit on the remote when it was last fetched. Push factory.yaml as the first one, see docker/README.md."
    fi
done

# SpecSmelter listens on loopback only. This makes the published port arrive there.
socat TCP-LISTEN:7879,fork,reuseaddr TCP:127.0.0.1:7878 &

specsmelter up --foreground &
smelter=$!

trap 'kill "$smelter" "$t3" 2>/dev/null || true' TERM INT

# Wait for the dashboard, so that the links are not lost between the messages of the start.
for _ in $(seq 60); do
    curl --silent --output /dev/null http://127.0.0.1:7878/ && break
    kill -0 "$smelter" 2>/dev/null || break
    sleep 0.5
done

if kill -0 "$smelter" 2>/dev/null; then
    t3_link="$(t3-link || echo "no link, see $HOME/t3.log")"
    cat <<EOF

================================================================
 Open in your browser:

   SpecSmelter  http://localhost:${SPECSMELTER_PORT:-7878}/
   T3 Code      $t3_link

 In the container:

${repositories:-   No repository yet, set TEST_REPOSITORY in docker/.env}

 The T3 Code link signs a browser in. It works once, for one hour.
 After that, this browser opens http://localhost:${T3_PORT:-3773}/
 New link: docker compose -f docker/compose.yaml exec factory t3-link
================================================================

EOF
fi

status=0
wait -n "$smelter" "$t3" || status=$?
kill "$smelter" "$t3" 2>/dev/null || true
wait "$smelter" "$t3" 2>/dev/null || true
exit "$status"
