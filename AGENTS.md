# Agent rules for OrchardScreen

## Everyday machines

- The test Mac and Windows desktop are in everyday use. Never print, log, or write `ORCHARDSCREEN_PASSWORD` to disk; never send visible input outside the CLI safety guards; never launch windowed programs on Windows unless the user asks for it in the current conversation.
- Build and test Windows projects from the Mac via `scripts/win run '<PowerShell>'`.

## Changelog

- Keep `CHANGELOG.md` in English, grouped under `### Added`, `### Changed`, and `### Fixed`, using concise single-line user-facing bullets.
