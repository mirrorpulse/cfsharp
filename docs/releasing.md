# Release and branch model

CfSharp keeps only two long-lived branches:

- `main` is the stable line. It accepts pull requests from `develop` only, requires the
  repository CI and branch-policy checks, and does not accept direct pushes.
- `develop` is the integration line. It may receive direct development pushes and pull requests.
  The preview workflow is started manually from this branch.

Short-lived feature or fix branches are created from `develop` and are removed after their pull
request is merged. A pull request targeting `main` must come from the repository's `develop` branch
and carry exactly one release label:

| Label | Version change |
| --- | --- |
| `breaking` | increment major, reset minor and patch |
| `feature` | increment minor, reset patch |
| `fix` | increment patch |

The release workflows query the public NuGet flat-container index for all three CfSharp packages
before calculating a version. Package projects keep `VersionPrefix` at `0.0.0`; every `dotnet pack`
invocation supplies an explicit version. This prevents a stale project-file version from becoming a
published package version.

## Preview releases

Run **Preview release** manually with `develop` selected. The default is a dry run. To publish,
enable `publish` and type `PUBLISH` in the confirmation field. The workflow increments the current
NuGet preview counter, runs the Release/API/trim/AOT and test gates, then freezes the three packages,
symbols, and metadata in a candidate artifact. After approval in the `preview` environment, the
publication job verifies the candidate and version, creates the immutable tag and a GitHub draft,
publishes the packages through NuGet trusted publishing, and makes the verified prerelease public.
The first run starts at `0.1.0-preview.1` when no CfSharp package exists on NuGet.org.

Before the first run, configure the NuGet trusted-publishing policy with:

- Repository owner: `mirrorpulse`;
- Repository: `cfsharp`;
- Workflow file: `preview.yml`;
- Environment: `preview`;
- GitHub Actions secret `NUGET_USER`: the NuGet profile name, not an email address.

The workflow requests a short-lived OIDC credential; no long-lived NuGet API key is stored in the
repository.

## Stable releases

1. Open a pull request from this repository's `develop` branch to `main`. Apply exactly one
   release label. For the first stable release, use `breaking` after confirming that NuGet
   has no stable version of any of the three packages.
2. Wait for the x64, ARM64, native ABI, and branch-policy checks and the required pull request
   review. GitHub then permits the promotion to `main`.
3. The push to `main` automatically starts **Stable release**. It identifies the unique merged
   release pull request for the exact commit and calculates the next stable version from NuGet.
   It builds and verifies the candidate with read-only repository permissions, freezes its asset
   inventory, and waits for the complete x64 and ARM64 CI on the promoted commit.
4. An eligible reviewer approves the `stable` deployment in GitHub Actions. When the environment
   prevents self-review, the person merging the pull request must differ from the deployment reviewer.
5. The publication job downloads the exact verified candidate, rechecks its version and inventory,
   creates the immutable `v<version>` tag using the workflow's GitHub token, and stages the packages,
   symbols, and metadata in a draft GitHub release before publishing to NuGet. After all three
   NuGet pushes succeed, `publish-github-release` verifies the tag and the draft's asset digests,
   then makes the release public. Manually running **Stable release** from `main` prepares a dry-run
   candidate only. Rerun the original push workflow to recover a failed stable publication.

Automatic tag creation requires the source commit to remain the tip of its release branch until
the tag is created. GitHub can restrict tag creation on commits with changed workflow files.
Once the tag exists, a retry can reuse it even if the branch advances, provided it resolves to the
exact release commit and the NuGet version is still available. The workflow never moves an existing tag.

For either channel, if `publish-github-release` fails, rerun that job on the same workflow run.
It uses the existing draft and the candidate's recorded digests. If preparation fails before any NuGet push,
inspect the failed attempt and remove any incomplete draft while keeping the matching tag before
retrying. If a NuGet push fails, check which packages NuGet accepted and keep the original Actions
artifact and draft for recovery.

Configure a second NuGet trusted-publishing policy with workflow file `release.yml` and environment
`stable`, using the same `NUGET_USER` secret. The first `breaking` release calculates `1.0.0`
when only preview versions exist or the package namespace is empty.

The documentation workflow generates the site from `main`. Its manifest records the source
commit. A manually dispatched documentation build can include a package version label such
as `1.0.0`. Select source that matches the supplied package version.

## Version and artifact rules

- `CfSharp.Native`, `CfSharp`, and `CfSharp.Storage.Sqlite` always share one calculated version.
- Preview and stable workflows retain package, symbol, manifest, support-matrix, SBOM, test, and
  clean-consumer evidence as GitHub artifacts.
- The sample MSIX is a sample host rather than a distributable product; formal MSIX release signing
  is not a CfSharp publication gate.
- A separate release-candidate channel and post-release observation program are intentionally not
  part of the current release model.
