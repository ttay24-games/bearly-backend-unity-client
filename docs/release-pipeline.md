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

## Required secrets (this repo)

| Secret | Used by | Scope |
| --- | --- | --- |
| `GRPC_CLIENT_NUGET_TOKEN` | `update-grpc-client.yml` | PAT with `read:packages` on `ttay24-games`, to read the private NuGet feed |
| `GITHUB_TOKEN` (built-in) | both workflows | default; pushes the release commit/tag and opens the update PR |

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
