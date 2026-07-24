# Release pipeline

How `com.tg24.bearlybackendclient` is versioned, kept in sync with the Bearly
backend proto, and shipped to OpenUPM.

## The two-repo picture

| Repo | Visibility | Owns |
| --- | --- | --- |
| `ttay24-games/TG24.BearlyBackend` | **private** | the `.proto` files and the `TG24.BearlyBackend.GrpcClients` .NET project |
| `ttay24-games/bearly-backend-unity-client` (this repo) | **public** | the Unity/UPM package published to OpenUPM |

The public package stays self-contained: the generated gRPC client is **bundled
as a managed DLL** inside the package, so public consumers never need access to
the private feed. This is the "hybrid NuGet" route — the private NuGet package
is the *source of truth* for the client, but the DLL is baked into the UPM
package at release time rather than restored on the consumer's machine.

## Flow

```
proto change in TG24.BearlyBackend (private)
        │
        ├─ backend publishes  TG24.BearlyBackend.GrpcClients  →  private GitHub Packages NuGet feed
        │        (and optionally fires a repository_dispatch to this repo)
        ▼
update-grpc-client.yml (this repo)
        │  pulls the pinned NuGet version, extracts the managed assemblies,
        │  bundles them into Runtime/Plugins, opens a `feat:` PR
        ▼
merge PR to main
        ▼
release.yml → semantic-release
        │  bumps package.json version, updates CHANGELOG.md,
        │  tags vX.Y.Z, creates a GitHub Release
        ▼
OpenUPM auto-builds the tag  →  new package version is live
```

## Versioning: semantic-release (replaces knope)

Config lives in [`.releaserc.json`](../.releaserc.json). It uses
[Conventional Commits](https://www.conventionalcommits.org/):

- `fix:` → patch, `feat:` → minor, `feat!:` / `BREAKING CHANGE:` → major.
- `tagFormat` is `v${version}` to match the existing `v0.1.1` tag so OpenUPM's
  configured tag pattern keeps working.
- The Unity `package.json` is npm-shaped; the `@semantic-release/exec` step
  writes `nextRelease.version` into it with `jq` (no `npm publish` — we don't
  ship to npm).

## What the backend repo (TG24.BearlyBackend) must do

This repo can't drive that private repo; it needs, on each proto change:

1. `dotnet pack` the `TG24.BearlyBackend.GrpcClients` project.
2. `dotnet nuget push` it to the repo's GitHub Packages feed
   (`https://nuget.pkg.github.com/ttay24-games/index.json`), versioned by tag or
   its own semantic-release.
3. (Optional but recommended) fire a `repository_dispatch` at this repo so the
   update is picked up automatically:

   ```yaml
   - uses: peter-evans/repository-dispatch@v3
     with:
       token: ${{ secrets.UNITY_CLIENT_DISPATCH_TOKEN }}   # PAT, repo scope on this repo
       repository: ttay24-games/bearly-backend-unity-client
       event-type: grpc-client-published
       client-payload: '{"version": "${{ steps.pack.outputs.version }}"}'
   ```

## Credentials (this repo)

No PAT and no stored package secret are required. Both workflows use the
built-in `GITHUB_TOKEN`:

| Token | Used by | How it gets access |
| --- | --- | --- |
| `GITHUB_TOKEN` (built-in) | `release.yml` | pushes the release commit/tag and creates the GitHub Release (same-repo, native) |
| `GITHUB_TOKEN` (built-in) | `update-grpc-client.yml` | reads the private client package via a one-time repo-access grant (below); opens the update PR |

### One-time setup: grant this repo read access to the private package

The client NuGet package lives in the private `TG24.BearlyBackend` repo, so
this repo's `GITHUB_TOKEN` needs to be added to the package's access list once:

1. Publish `TG24.BearlyBackend.GrpcClients` to GitHub Packages at least once
   (so the package exists).
2. Open the package: org **Packages** tab → `TG24.BearlyBackend.GrpcClients`
   → **Package settings**.
3. Under **Manage Actions access**, add `bearly-backend-unity-client` with the
   **Read** role.

That's it — `update-grpc-client.yml` requests `permissions: packages: read` and
authenticates with `GITHUB_TOKEN`; no secret to store or rotate.

> The repo-access grant + `GITHUB_TOKEN` path is rock-solid for `ghcr`
> containers and generally works for the NuGet registry. On the very first run,
> confirm the restore step authenticates; if GitHub Packages ever rejects the
> built-in token for this package type, fall back to a short-lived GitHub App
> token (`actions/create-github-app-token` with `packages: read`) — the rest of
> the workflow is unchanged.

Notes / caveats worth knowing:

- **Branch protection on `main`:** semantic-release pushes the release commit
  directly to `main`. If `main` is protected, allow the action (or a bot) to
  bypass, or move the version bump to a release PR.
- **PR checks:** branches pushed with the built-in `GITHUB_TOKEN` don't trigger
  other workflows, so the Unity validation workflow won't auto-run on the
  update PR. Swap in a PAT for the push/`gh pr create` step if you want CI to
  run on it.
- **Plugins folder name:** assemblies are bundled under `Runtime/Plugins/mac`,
  but they're all AnyCPU managed assemblies (not mac-specific). Renaming to
  `Runtime/Plugins/dotnet` would be clearer; the workflow's `PLUGINS_DIR` is the
  single place to change if you do.
- **Slimming further (optional):** the public deps (Google.Protobuf,
  Grpc.Core.Api, System.*) are also available via the UnityNuGet scoped registry
  (`org.nuget.*`, already configured in `manifest.json`). You could stop
  bundling those and declare them as `org.nuget.*` package.json dependencies,
  leaving only the private client DLL bundled. Not done here to keep the change
  faithful to today's layout.
```
