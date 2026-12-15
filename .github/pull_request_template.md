<!-- See CONTRIBUTING.md and docs/rules.md. One change per pull request. -->

## What changed and why

## Fit

<!-- Rules N1 and N2. What did you try in app code, by composing bibui's API or with the app's own functions and data structures, and why does it fall short? If the change adds a capability, name the smallest primitive it needs (rule N6), and say whether the PR adds more than that. "Not applicable" for a bug fix. -->

## Rules

<!-- Only deviations: each rule this change departs from, by number, and why. Also any known debt the change touches or pays off. Also list anything else this PR changes besides its main change, such as a bug fixed along the way. Otherwise write "Follows the rules." -->

## Shape and hosts

<!-- Only for a feature that needs the OS: its shape (rule P1), and which hosts relay it and what an app sees on the others (rule P12). Otherwise delete this section. -->

## What a reviewer should decide

<!-- Anything open: a design choice, a public API change, a breaking change. -->

## Public API and pixels

- [ ] The public API is unchanged, or the change is explained here (`docs/versioning.md`).
- [ ] Pixels are unchanged, or the change is intended: gallery pages affected and before/after screenshots below.
- [ ] Breaking changes and user-visible additions or fixes have an entry in `CHANGELOG.md` under *Unreleased*.
- [ ] Tests come with the change (a behaviour or layout test; a gallery page for a new component).
- [ ] For a feature that needs the OS: tested on both sides without a real OS (rule P14).
- [ ] Code that runs every frame allocates nothing in a steady frame (rule M1).

## Checks

<!-- With numbers: every project in CI's build list builds in Release with 0 warnings, and which test programs you ran, with their results. -->
