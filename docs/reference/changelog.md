---
_description: "Where to read what changed in each release, and how the two release lines are versioned"
---

# Changelog

Every change that users can see is listed in
[`CHANGELOG.md`](https://github.com/allandecastro/vela/blob/main/CHANGELOG.md), newest first. Each release also has a
[GitHub Release](https://github.com/allandecastro/vela/releases) whose notes are its changelog section.

## Two release lines

Vela ships two lines, each with its own version and its own changelog sections:

| Line | Packages | Section heading |
| --- | --- | --- |
| Framework | `Vela.Messages`, `Vela.Plugins`, `Vela.Testing` (always the same version) | `## [X.Y.Z] - date (Vela.Messages + Vela.Plugins + Vela.Testing)` |
| CLI | `Vela.Cli` | `## [X.Y.Z] - date (Vela.Cli)` |

The two lines have their own version numbers: a CLI version does not tell the framework version. Each CLI release
scaffolds against one framework line, named in its section ("`vela init` scaffolds against framework 0.48.0"), and
`vela init` picks the newest patch of that line. Update the CLI (`dotnet tool update --global Vela.Cli`) to scaffold
against a newer framework minor.

## Reading a section

- **`## [Unreleased]`** lists what is merged but not published yet.
- Under **`Unreleased`**, entries are grouped by kind and line: `Changed (Framework, breaking)`,
  `Added (Framework)`, `Changed (Framework)`, `Fixed (Framework)`, the same four for the CLI, and `Docs`.
- A released section belongs to one line, so its headings drop the line: `Changed (breaking)`, `Added`, `Changed`,
  `Fixed`.
- Before 1.0, a minor version (`0.y`) may break: a breaking entry says what to change in your code. A patch version
  (`0.y.z`) only fixes.
