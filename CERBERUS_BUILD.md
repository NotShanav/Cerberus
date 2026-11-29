# Cerberus: how it builds on GitHub
- Push to `main` or open a PR: `.github/workflows/build.yml` compiles `Argus.sln` (compile check only, no installer).
- Installer + portable zip: push a tag like `v1.0.0` (or Actions > Release > Run workflow, enter a version). `release.yml` publishes self-contained win-x64, makes `Cerberus-<ver>-win-x64-portable.zip` and `Cerberus-Setup-<ver>.exe` (Inno Setup) and attaches them to a GitHub Release.
- Part A + Part B were written separately and never compiled together: the first CI run may show a few small compile errors. Paste the log to Claude to fix them.
