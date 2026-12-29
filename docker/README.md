# Test environment in Docker

A container with SpecSmelter built from this working tree, T3 Code, Claude Code, git, Node.js and the .NET SDK. It is for trying out changes, not for running a factory.

## Start

Once, before the first start:

```bash
cp docker/.env.example docker/.env && chmod 600 docker/.env
# put the GitHub token into docker/.env (see below); Claude Code uses the login of your machine
```

Then, every time:

```bash
docker compose -f docker/compose.yaml down -v      # delete everything from the last time
docker compose -f docker/compose.yaml up --build
```

`down -v` deletes the volume of this test environment, so every start is a clean one with the current `docker/config.yaml`. Config, run records, clones and T3 Code threads in the container are gone, also work of agents that was not pushed. Your `~/.claude` and the repository on GitHub are not touched.

> The new factory knows nothing of the old runs. Issues and pull requests that were in progress stay on GitHub, and nobody works on them any more. Close them before you start again.

To go on where you stopped, leave out `down -v`.

When everything runs, the log shows a block with two links to open in your browser:

| Page | Address | Sign-in |
|---|---|---|
| SpecSmelter dashboard | <http://localhost:7878/> | none for reading |
| T3 Code | <http://localhost:7878/t3> | none: SpecSmelter signs your browser in |

In T3 Code you see the threads of the agents and can follow a run. The dashboard has a button for T3 Code and a link to the thread of every run; each click signs your browser in with a new token.

Only this machine reaches the two pages. To open them from another one, change both `127.0.0.1` in `docker/compose.yaml` to `0.0.0.0` and set `publicHost` in `docker/config.yaml` to the name or IP address of this machine. Then everybody who reaches the dashboard can also use T3 Code and with it run commands in the container, which holds your Claude login and the GitHub token. Do that only in a network you trust.

After a change in the source, start again in the same way.

## Logins

- **Claude:** the container mounts your `~/.claude`, so it uses your login, settings, skills and plugins. Runs count against the limits of your subscription. `~/.claude.json` is copied at every start; changes to the copy stay in the container. You must be logged in with a login file (`~/.claude/.credentials.json`). On macOS, Claude Code keeps the login in the keychain instead, so there you log in once inside the container.
- **GitHub:** a fine-grained token that can only touch a test repository, see [Create the GitHub token](#create-the-github-token).

> The mount is writable, because Claude Code renews its login there. Agents and gates in the container can therefore read your login and past sessions, and change your settings, skills and hooks, which Claude Code then uses on your machine too. Test only with repositories and tickets you trust.

T3 Code and the agents start without the GitHub token. T3 Code therefore cannot fetch from GitHub; the container switches that off (`newWorktreesStartFromOrigin`), because SpecSmelter fetches before every run. This is no wall: they run as the same user as SpecSmelter.

## Create the GitHub token

1. Create a repository for testing on GitHub, for example `you/factory-test`. It may be empty. Issues must be on (*Settings → General → Features*).
2. Open <https://github.com/settings/personal-access-tokens/new> (*Settings → Developer settings → Personal access tokens → Fine-grained tokens → Generate new token*).
3. Fill in the form:

   | Setting | Value |
   |---|---|
   | Token name | `factory-test` |
   | Resource owner | the account or organization that owns the test repository |
   | Expiration | 30 days, or as long as you test |
   | Repository access | *Only select repositories* → the test repository |

4. Under the repository permissions, set these and leave the rest on *No access*:

   | Permission | Access | What for |
   |---|---|---|
   | Issues | Read and write | read specs and tickets, set labels, comment |
   | Pull requests | Read and write | open and update pull requests |
   | Contents | Read and write | clone, push branches, merge if the project allows it |
   | Actions | Read-only | CI results and logs |
   | Commit statuses | Read-only | results of CI systems outside GitHub Actions |
   | Metadata | Read-only | GitHub sets it by itself |

5. Generate the token and copy it at once; GitHub shows it only this time. An organization may have to approve it before it works.
6. Put it into `docker/.env`:

   ```bash
   SPECSMELTER_GITHUB_TOKEN=github_pat_...
   ```

7. Start the container with `docker compose -f docker/compose.yaml up`. If it runs already, run the same command again: `restart` does not read `docker/.env` again. This keeps the volume.

`specsmelter check` in the container shows whether the token is found and reaches the repository, once the repository is [set up](#set-up-a-test-repository).

## Set up a test repository

**1. Start the factory.** Set `TEST_REPOSITORY` in `docker/.env` before the start. On the first start the container runs `specsmelter add`: it clones the repository and brings it into the factory, which creates the labels. The dashboard then says that `factory.yaml` is missing in the repository. Until it is there, nothing starts.

**2. Add `factory.yaml` on your machine**, not in the container. It holds the project's settings: which commands must pass, what may be merged, and, if you want, who may start work.

```bash
git clone https://github.com/you/factory-test ~/git/factory-test
dotnet run --project src/SpecSmelter.Cli -- init ~/git/factory-test    # or, if it is installed: specsmelter init ~/git/factory-test

cd ~/git/factory-test
# read factory.yaml; add build and test commands under "gates" only if the project has no CI
git add factory.yaml && git commit -m "Add SpecSmelter settings" && git push -u origin HEAD
```

`init` only prepares the repository. It needs no GitHub login on your machine, because the factory in the container creates the labels.

**3. Wait for the next poll** (30 seconds). The factory finds the file by itself, and the note in the dashboard goes away. No restart is needed.

An empty repository is fine: the commit with `factory.yaml` is then its first one. Push it to `main`.

### Try it with a demo

When the repository is set up, let the factory do something. Run this on your machine; it needs a login on GitHub (`gh auth login`):

```bash
dotnet run --project src/SpecSmelter.Cli -- demo ~/git/factory-test
```

The first call prepares the repository for automatic merging and says what to commit and push. The second one creates three tiny, independent tickets and releases them; the factory works on them at the same time. `--count N` creates another number, and `--failing N` adds tickets that a review always refuses, so that you see what happens when the factory needs a person. You can start several demos side by side. The main [README](../README.md#try-it-with-a-demo) has the details.

### More repositories

Add another repository while the factory runs. The token must have access to it:

```bash
docker compose -f docker/compose.yaml exec factory specsmelter add https://github.com/you/another
docker compose -f docker/compose.yaml exec factory specsmelter remove another
```

### The clones in the container

You normally do not need them. They are under `~/repos`:

```bash
docker compose -f docker/compose.yaml exec factory bash -c 'cd ~/repos && exec bash'
```

If the log says that the repository was not added, for example because the token lacked a permission, repair the cause and start the container again with `up`; it then tries again.

## Good to know

- The home folder is a volume. Without `down -v`, config, run records, clones and threads survive a restart and a new image.
- `docker/config.yaml` is copied only when the volume is new. After a change there, start with `down -v`. To keep the volume, change `~/.config/specsmelter/config.yaml` in the container instead and restart it.
- `down -v` also forgets repositories that you added by hand. Only `TEST_REPOSITORY` is added again by itself.
- `docker compose -f docker/compose.yaml logs -f factory` shows what the factory does. For every command and request, set `SPECSMELTER_LOG_LEVEL=debug` in `docker/.env` and run `up` again.
- T3 Code logs to `~/t3.log` in the container.
- Docker caches the installed versions of Claude Code and T3 Code. Set `CLAUDE_VERSION` or `T3_VERSION` in `docker/.env` for a fixed version, or build with `--no-cache` for the newest.
- `SPECSMELTER_PORT` and `T3_PORT` in `docker/.env` change the ports on your machine. With another `SPECSMELTER_PORT`, the links to threads on tickets and pull requests do not fit; those in the dashboard do.
