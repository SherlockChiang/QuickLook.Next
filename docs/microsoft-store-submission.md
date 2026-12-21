# Microsoft Store submission and evidence

This repository has two intentionally separate Windows distribution channels:

- GitHub Releases keep the current signed sideload package and its pinned
  `CN=QuickLook Next Development` certificate.
- Microsoft Store receives a Store-identity package that Microsoft re-signs for
  customers after certification.

The split is required by the Store package rules and prevents a Store identity
change from breaking existing sideload upgrades.

## Lumpeek update

On 2026-12-15 Microsoft flagged the 1.0.6.0 submission under 10.1.1.1
(Inaccurate Representation) for including another software title in the
product name. The affected listings are en-US, zh-CN and zh-TW. Lumpeek
is reserved on the existing product. Retain the original reservation while
the previous version is live.

Before submitting, verify all three Product name fields, descriptions,
release notes and screenshots against the new build. Check the compiled
AppName and AppBrandText.Text resources in each language. Keep the package
identity, publisher subject, startup task ID, storage paths and update URLs
stable. The website banner is an illustration, not a Store screenshot.

## Status Reconciled On 2026-09-05

- The owner confirmed initial `1.0.0.0` x64 Store certification; both tracked
  READMEs record that result. The initial launch is no longer an unsubmitted draft.
- GitHub latest is [`v1.0.1`](https://github.com/SherlockChiang/QuickLook.Next/releases/tag/v1.0.1),
  published on 2026-09-01 from `a64b60cc56c703d22b358392102dc9d32db67499`.
- The [`1.0.1.0` Store candidate run](https://github.com/SherlockChiang/QuickLook.Next/actions/runs/33403260965)
  succeeded on 2026-08-31 from that same commit. Its local manifest records
  `sourceVersion=1.0.1`, `storeVersion=1.0.1.0`, the Store identity below, x64,
  and an unsigned upload candidate. Local MSIX/upload hashes were rechecked:

```text
MSIX SHA-256:       edfdc3058f51e136207f55229198a066902eccce45d1ae2461d3d3179571f7a0
MSIXUPLOAD SHA-256: f90608c57c5899e8e24b073893ef4e57106d5c5d8c7494c3cab9677fe35f24d8
```

Partner Center was not inspected in this reconciliation. Candidate generation
does not establish the `1.0.1.0` submission's current certification or customer
availability. Store-signed installation/upgrade evidence and packaged visual
acceptance remain separate from the initial owner-confirmed certification.
Later local commits are not included in either artifact above.

The active delivery queue is `E26-01`/`E26-06` in `implementation-todo.md`.
`verification-baseline.md` records the newer local no-package validation, not a
Store update. The first-candidate and listing sections below retain historical
evidence; unchecked evidence tasks must not be inferred complete from a build.

## Confirmed Microsoft requirements

The current Microsoft Learn guidance says:

- Store MSIX submissions do not need a CA-trusted certificate. Microsoft
  re-signs the package after certification.
- A Store package's fourth MSIX version component is reserved for Store use and
  must be `0` when uploaded. The first component must not be `0`.
- The manifest values for package identity are case-sensitive and must exactly
  match the values shown by Partner Center's **View app identity details**.
- `.msix`, `.msixbundle`, and `.msixupload` are supported package forms;
  `.msixupload` is the preferred submission container when symbols are supplied.
- Windows App Certification Kit (WACK) should be run before submission.

References:

- [App package requirements for MSIX apps](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements)
- [Code signing options for Windows app developers](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/code-signing-options)
- [Microsoft Store publish overview](https://learn.microsoft.com/en-us/windows/apps/publish/)

## Current Store product

The `Lumpeek` name is reserved in Partner Center for the existing
`MSIX or PWA app` (product ID `9PM0XKBFJC6R`). The Store identity is now
available and must be passed to the Store-only packaging workflow:

```text
Package/Identity/Name:                 Uranus92.QuickLookNext
Package/Identity/Publisher:            CN=FDE9F71C-A397-410B-81EE-36E18F4325E5
Package/Properties/PublisherDisplayName: Uranus92
Store ID:                              9PM0XKBFJC6R
Store page:                            https://apps.microsoft.com/detail/9PM0XKBFJC6R
```

Configure the three repository variables consumed by
`.github/workflows/store-package.yml` with the exact values above:

```text
MICROSOFT_STORE_PACKAGE_IDENTITY_NAME=Uranus92.QuickLookNext
MICROSOFT_STORE_PUBLISHER=CN=FDE9F71C-A397-410B-81EE-36E18F4325E5
MICROSOFT_STORE_PUBLISHER_DISPLAY_NAME=Uranus92
```

The current package manifest intentionally remains the sideload identity:

```text
Name:              SherlockChiang.QuickLookNext
Publisher:         CN=QuickLook Next Development
PublisherDisplayName: Lumpeek
```

Never replace those sideload values with the Store identity. The historical
Store launch used `1.0.0.0`; the verified subsequent candidate uses `1.0.1.0`
from `VERSION=1.0.1`, matching the GitHub release's semantic version. Future
candidates must derive from one monotonic source version and retain each
channel's identity. Record source SHA and package hash as well as version:
unreleased local changes can still carry the same `VERSION` until release prep.

## Identity and package checklist

Before building each candidate, keep these exact values in the Store-only
configuration and review the remaining submission inputs:

- package identity name, publisher subject, and publisher display name (recorded
  above and supplied through repository variables);
- Store version (generated from that candidate's `VERSION`);
- supported architecture(s) and minimum Windows build;
- Store listing languages and support URL;
- privacy-policy URL and contact address;
- age rating and capability declarations.

The Store build must regenerate `resources.pri` with the Store package identity;
changing only `AppxManifest.xml` is invalid because the PRI primary resource map
is identity-bound. The candidate must also pass the existing payload proof,
architecture guards, MSIX manifest validation, WACK, install, update, and
uninstall checks before upload.

## First real-identity candidate evidence

The first `1.0.0.0` candidate was built from commit
`14d11921040c1f7e5e04f15389f4bb023c3c1f78` on 2026-08-17. The local package
validation confirmed the Store manifest identity, an x64 architecture, an
unsigned package, and a `resources.pri` primary map named
`Uranus92.QuickLookNext`. The local artifact hashes were:

```text
MSIX:       a186bcca6ede4a2ba1c125429e161b3df94d7aa13ba5fd93694b478ac6994c9a
MSIXUPLOAD: b15ddb528ae2f38e90d49c802c85d6df82f37dae64f9ef615b95723cb022fa85
```

The manual `Microsoft Store Candidate` workflow run
[`32035898127`](https://github.com/SherlockChiang/QuickLook.Next/actions/runs/32035898127)
completed successfully from the same commit. It produced artifact ID
`9290943884` (`QuickLook.Next-Microsoft-Store-1`), whose outer artifact ZIP is
114,541,774 bytes with SHA-256
`c555fb10fc8cf17c88e2c0f7e26ab11988f0e1c0b8fae34b8612362e008eb660`.
GitHub attestation
[`41157969`](https://github.com/SherlockChiang/QuickLook.Next/attestations/41157969)
covers the MSIX, `.msixupload`, and metadata manifest as three subjects and is
anchored in the Sigstore Rekor transparency log. The ordinary CI run
[`32035883651`](https://github.com/SherlockChiang/QuickLook.Next/actions/runs/32035883651)
also passed its release checks, dependency audits, and website build.

At the time of the first-candidate build record, no candidate had been installed
or uploaded to Partner Center. This is historical, not the current submission
state; initial certification was subsequently owner-confirmed as recorded above.
WACK and clean install/update/uninstall evidence must still be retained for each
release candidate instead of inferred from successful certification.
Because the candidate is intentionally unsigned for Microsoft to re-sign, it
is not itself a valid local AppX installation/update subject. Those tests must
use a Store-signed flight/acquisition package after Partner Center processing,
or a separately produced test-signed copy whose identity and certificate are
clearly kept out of the submission artifact. Never add the sideload signature
to the Store candidate.

## Historical Listing Checklist And Outstanding Evidence

- [x] Draft English, Simplified Chinese, and Traditional Chinese descriptions.
- [x] Draft short descriptions and feature highlights.
- [x] Record current listing field limits and desktop screenshot requirements.
- [x] Record the support URL and deployed privacy-policy URL.
- [x] Draft `runFullTrust`, startup-task, network-behavior, and certification
  notes.
- [ ] Export Partner Center's live listing CSV and map the three locale drafts
  onto its unchanged schema.
- [ ] Confirm the category and complete the live IARC age-rating questionnaire.
- [ ] Capture final-candidate screenshots at the Store-requested dimensions.
- [ ] Produce the optional 300 x 300 Store tile icon and any promotional art
  selected for the first listing.
- [ ] Record Store-signed clean-install, update, rollback, and uninstall tests.

The local build does not submit to Partner Center or reserve a product.
Future submissions require explicit owner confirmation after candidate and
listing review; successful local packaging must not be described as publication.
