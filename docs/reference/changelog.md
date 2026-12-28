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

`vela init` scaffolds a project against the newest framework release of its own minor version, so update the CLI
(`dotnet tool update --global Vela.Cli`) to get projects on the newest framework.

## Reading a section

- **`## [Unreleased]`** lists what is merged but not published yet.
- Each section groups its entries by kind and line: `Changed (Framework, breaking)`, `Added (Framework)`,
  `Changed (Framework)`, `Fixed (Framework)`, the same four for the CLI, and `Docs`.
- Before 1.0, a minor version (`0.y`) may break: a breaking entry says what to change in your code. A patch version
  (`0.y.z`) only fixes.
