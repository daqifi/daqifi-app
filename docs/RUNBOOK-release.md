# Runbook: publishing a release (#344)

Everything the release pipeline does is automatic. What is **not** automatic is the handful of
decisions around it, and each one has a way of going quietly wrong: a tag the tree disagrees
with, a release published before the update was tested, a stable version signed by the test
certificate. This is the order to do them in.

It does not repeat what is already written down:

| For | Read |
| --- | --- |
| Testing that the update itself works | [`RUNBOOK-updates.md`](RUNBOOK-updates.md) |
| The first WinGet submission, and which release goes first | [`../installer/winget/README.md`](../installer/winget/README.md) |
| macOS and iOS signing | [`RUNBOOK-macos-ios.md`](RUNBOOK-macos-ios.md) |
| Why the channels are what they are | [`distribution-strategy.md`](distribution-strategy.md) |

## What ships today, and what does not

| Platform | State |
| --- | --- |
| **Windows** | MSI + update package, signed by Azure Artifact Signing. Full path. |
| **Linux** | AppImage + update package, unsigned by design. Full path. |
| **macOS** | **Not in the pipeline.** Blocked on #350, itself blocked on #109. A macOS build is still a hand build, and an un-notarized one will not launch from a download. |
| **Android / iOS** | Out of scope by store policy — see #341. |
| **WinGet** | Manifests are built and checked on every stable release. The pull request is **not** opened until `WINGET_TOKEN` exists and `DAQiFi.DAQiFi` is already in winget-pkgs. Without it the job writes a notice and succeeds. |

## One-time state, and who holds it

None of this is in the repository, so it is invisible until it fails.

| Where | Name | Purpose | Set? |
| --- | --- | --- | --- |
| `release` environment secret | `AZURE_CLIENT_ID` | the signing identity `daqifi-app-signing-ci` | yes |
| `release` environment secret | `AZURE_TENANT_ID` | the DAQiFi tenant | yes |
| `release` environment secret | `AZURE_SUBSCRIPTION_ID` | the subscription holding the signing account | yes |
| `release` environment variable | `SIGNING_CERT_PROFILE` | which certificate profile signs | yes — see the next section |
| repository secret | `WINGET_TOKEN` | classic PAT, `public_repo`, owned by an account whose `winget-pkgs` fork exists | **no** |

There is no key, no `.pfx` and no password anywhere in that list, and nothing to renew. Artifact
Signing keeps the certificate in Microsoft's service, where it lasts three days and rotates on
its own; a release run proves who it is with the run's own OIDC token. If signing ever breaks,
the thing to check is the federated credential's subject — `repo:daqifi/daqifi-app:environment:release`
— which is why the Windows job declares that environment.

## The signing profile: test until proven, then production

Two profiles exist on the signing account `daqifisigning`:

| Profile | Signature |
| --- | --- |
| `daqifi-public-trust` | trusted by Windows. What a real release uses. |
| `daqifi-public-trust-test` | signed by a root Windows does **not** trust. Exercises the pipeline without a real signature. |

`SIGNING_CERT_PROFILE` starts on the **test** profile deliberately, so the first run through
proves OIDC, the certificate profile and vpk's signing path without putting a real signature on
an unproven pipeline. A stable tag is refused while it is set that way, so the worst case is a
failed run and not a bad release. Prereleases are allowed either profile.

Flip it once a run has signed successfully:

```
gh variable set SIGNING_CERT_PROFILE -R daqifi/daqifi-app --env release --body daqifi-public-trust
```

## Publishing

### 1. Make the tag and the tree agree

The tag must be `v<DaqifiAppVersion>` with an optional prerelease suffix, and
`Daqifi.Avalonia.Desktop/app.manifest` must carry `<DaqifiAppVersion>.0`. The `version` job
checks this and stops the run if they disagree, because a tag that disagrees with the tree ships
packages the updater compares wrongly and a Sentry release under the wrong name.

Only these suffixes exist, and their order is the order the in-app updater uses:
`-alpha.N`, `-beta.N`, `-rc.N`, then the bare stable version. Anything else the run refuses.

### 2. Push the tag

```
git tag v4.1.0 && git push origin v4.1.0
```

That is the whole trigger. To rebuild an existing tag — after fixing the workflow itself, not
the app — use the workflow's `workflow_dispatch` with that tag instead; it checks out the tag,
never the branch the run starts from.

### 3. Read the run before trusting it

The run creates the release as a **draft** and attaches the Windows MSI, both update packages
and the update feeds. Three things are worth looking at rather than assuming:

- **`Decide and check what signs this build` echoes the metadata it wrote**, including the
  certificate profile. It is the first step after the checkout, it has no condition of its own,
  and it is the only place the signer is decided. Confirm the profile is the one you meant.
- **`Pack the MSI` logs `Using Azure Trusted Signing (endpoint: …)`.** If instead it wrote
  `::notice::Nothing is configured to sign this build`, the release is unsigned and the run
  still went green. A **prerelease** is allowed to do that — a fork must still build — which is
  exactly why the line has to be read rather than assumed. A **stable** tag with no signer is
  refused outright, in the step above (see the refusals below).
- **The MSI's Digital Signatures tab says `DAQiFi, LLC`** once the production profile is in use.
  This is #342's acceptance check and it needs a real download on a clean machine.

One case breaks the rule above: if `WINDOWS_SIGN_PARAMS` is set, that certificate signs instead
of Artifact Signing, and the pack log carries **no** `Using Azure Trusted Signing` line even
though the build is signed. The decide step says so (`WINDOWS_SIGN_PARAMS is set; signing with
that certificate, not Artifact Signing`). That override is also the one signing path that can
involve credentials of its own, so the "nothing to store or renew" above is true of Artifact
Signing and not of it. Nothing uses it today.

### Refusals you can hit, and what each means

All three stop the run before anything is packaged:

| Message | Cause |
| --- | --- |
| `… is a stable release and nothing is configured to sign it` | no signer at all, usually a `release` environment that was deleted and recreated empty |
| `… must be signed by daqifi-public-trust, but SIGNING_CERT_PROFILE is '…'` | still on the test profile; see the profile section above |
| `SIGNING_CERT_PROFILE is unset on the release environment` | the variable is missing while the Azure secrets are present |

### 4. Test the update while it is still a draft

[`RUNBOOK-updates.md`](RUNBOOK-updates.md) draft gate. Do not skip this because the build looks
fine: the failure it catches is an update that silently never arrives, which is indistinguishable
from having nothing to offer.

### 5. Write the notes and publish

The draft's notes say "Notes to follow" — replace them. Publishing a **stable** release fires
the WinGet workflow; publishing a prerelease does not.

Then the two rows of `RUNBOOK-updates.md` that only a published release can exercise.

## You get one attempt per tag

The attach step **refuses to replace the files of a release that is already published**, and
fails the run instead:

> Release vX is already published, so its files are not replaced: a failed upload would break the
> live update feed. Ship the correction as a new version; nothing was uploaded.

This is deliberate. A half-finished upload over a live release leaves users' update feed pointing
at files that do not exist. **The correction for a bad published release is a new version**, not a
re-run — and withdrawing the bad one is in `RUNBOOK-updates.md`.

Two related refusals, both recoverable:

| Message | Fix |
| --- | --- |
| `has prerelease=X, but the tag says prerelease=Y` | tick or untick the release's "Set as a pre-release" box, re-run |
| `PACK_ID changed from Daqifi.App` | revert it. Changing it strands every installed copy on its current version |

## Before the first stable signed release

- [ ] #755 merged, so the pipeline signs at all
- [ ] one prerelease run signed with the test profile, log read
- [ ] `SIGNING_CERT_PROFILE` flipped to `daqifi-public-trust`
- [ ] one prerelease run signed with the production profile, and a downloaded MSI showing
      `DAQiFi, LLC` on a clean Windows machine (#342)
- [ ] `RUNBOOK-updates.md` run for that pair of releases (#352)
- [ ] WinGet: first submission by hand, then `WINGET_TOKEN` (installer/winget/README.md)

SmartScreen is worth one sentence of expectation management: a trusted signature removes
"Unknown publisher", it does not remove the SmartScreen prompt. Reputation accrues with download
volume, and since 2024 an EV certificate does not shortcut that either — see
`distribution-strategy.md`.
