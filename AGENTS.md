# Working on bibui

These steps are for anyone changing bibui, agent or person. They point to the
documents that hold the rules; they do not repeat them.

## Before writing code

1. Read the Architecture part of [docs/architecture.md](docs/architecture.md)
   and all of [docs/rules.md](docs/rules.md).
2. Check that the change belongs in bibui (rules N1 and N2). Could it be built
   in the app, by composing bibui's API, or with the app's own functions and
   data structures? If so, it does not belong in bibui. If you are unsure, say
   so in the issue and stop there.
3. For a feature that needs the OS, name its shape (rule P1) before writing
   code.

## While writing

4. Follow the rules. Where you deviate from one, note the rule's number and
   why; the pull request asks for it. When you replace an API, check each
   call site against the rules; don't just swap the name.
5. One change per pull request. A new capability in a lower layer and the
   feature built on it are two pull requests.

## Before opening the pull request

6. Review your own diff against every rule in `docs/rules.md`, using each
   rule's "Breaks it" line. For every new type, ask whether it is a primitive
   or a combination of primitives. A combination needs a reason beyond
   convenience (rule E1).
7. Build every project in CI's build list in Release with 0 warnings, and run
   the test programs your change affects. Test without a window where you can,
   with a test `OSWindow` (see "Testing without a window" in
   `docs/architecture.md`).
8. Fill in the pull request template. Building, testing and the rest of the
   process are in [CONTRIBUTING.md](CONTRIBUTING.md).

## Building an app with bibui

Agents building bibui apps: read these documents first. They say how to structure and build your app.

- [docs/model-architecture.md](docs/model-architecture.md): the model, its tree, commands and context, view state and scratch.

Before writing code, present the app's nodes, the data structures they are read into, and its commands and context,
and agree them with the user.

To see and drive a running app, use `bibui-cli`: read its state with `model.get`, change it with its commands. Use
`ui.*` only to show or test the UI itself.

An app can always follow this design. If you are sure you cannot, you are most likely doing something wrong: stop
and tell the user, and talk it through before going on.
