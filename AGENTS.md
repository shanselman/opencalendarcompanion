# Definition of done

- Run `pwsh -File .\scripts\verify.ps1` on Windows. PR CI uses the same entry point. For a fix, demonstrate a failing case before the fix and a pass afterward.
- For window behavior, exercise the changed interaction in the [synthetic desktop fixture](.github/skills/verify/SKILL.md). Use a disposable, offline Windows desktop only. Do not launch the signed-in apps, move host windows or change the user's display settings.
- Report the revision (including uncommitted changes), commands, observed results and evidence paths. Separate actual interactions from simulations and untested cases. Give exact remaining steps for anything blocked; a passing build is not desktop proof.
