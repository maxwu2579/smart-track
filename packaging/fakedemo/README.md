# Internal Fake DEMO packaging

Builds the one-click **INTERNAL FAKE DEMO** package of Smart Track V2: FakeCamera and FakePLC only, synthetic data, a dedicated local Demo database. It is **not** a production release. The package's own user guide is `template/README_ZH.md`; its limitations are in `template/KNOWN_LIMITATIONS.md`; the Owner's manual checklist is `template/OWNER_VERIFICATION_ZH.md`.

## Contents

| Path | Purpose |
|---|---|
| `build_package.py` | Builds the package folder, a versioned ZIP and its `.sha256` from one commit |
| `requirements-demo.lock.txt` | Full backend runtime lock with wheel hashes (CPython 3.12 win_amd64); the versions the backend tests ran against |
| `template/` | Copied into the package: `Setup/Start/Stop/Reset/Verify-DEMO.cmd`, `scripts/*.ps1` (Windows PowerShell 5.1), `demo/*.py` (Demo database guard, backend launcher, check, reset, seed), `demo/seed_data.json` (approved synthetic data), the Chinese guide and checklists |
| `checks/check_package.py` | Focused non-GUI checks of a built package (contents, checksums, Fake-only configuration, no hardware path, guard logic, refusal paths, script safety, secrets scan, offline migration rendering, ZIP) |

The Demo never uses the development or integration-test database: the database URL is built from fixed constants (`smarttrack_fakedemo`, role `smarttrack_fakedemo_user`, `127.0.0.1`), never read from the environment or a `.env` file, and the live connection must match the identity Setup recorded before anything starts or is reset. The backend launcher (`template/demo/demo_backend.py`) is non-destructive; the test fixture `backend/tests/fake_backend_server.py` is never packaged.

## Build

Prerequisites: the repository-local .NET SDK (`.dotnet\dotnet.exe`), the backend virtual environment (`backend\.venv`, used for `pip download`), Python 3.12 and network access to NuGet and PyPI.

```powershell
# from C:\Dev\SmartTrackV2, with HEAD at the commit to package and a clean working tree
$commit = git rev-parse HEAD
python -I -B packaging\fakedemo\build_package.py --repo . --commit $commit --version 0.1.0 --channel release --out C:\Dev\SmartTrackV2-FakeDemo-Releases
```

Result in `--out`: `SmartTrackV2-FakeDemo-<version>-<sha7>\` (the package), `SmartTrackV2-FakeDemo-<version>-<sha7>.zip` and `.zip.sha256`. The build stops if any of them already exists: nothing is ever overwritten.

- Everything comes from `git archive <commit>`, including this folder: the package can be rebuilt from the commit alone, and uncommitted work never enters it.
- `--channel release` requires a clean working tree and HEAD at the commit. `--channel candidate` is a pre-release; `--packaging-from-worktree` (candidate only) rehearses an uncommitted packaging change and is recorded as such in the manifest.
- Downloaded wheels must match the committed hash lock, or the build stops.
- The label (`INTERNAL FAKE DEMO - CANDIDATE|RELEASE <version> - NOT PRODUCTION READY`) is written into every script, tool and document; `RELEASE_MANIFEST.json` records the version, channel, source commit, the packaging tree, the excluded working-tree changes and the SHA-256 of `SHA256SUMS.txt`.

## Check

```powershell
# with the Demo virtual environment that Setup-DEMO creates (or any Python 3.12 environment with the locked packages)
& "$env:LOCALAPPDATA\SmartTrackV2-FakeDemo\venv\Scripts\python.exe" -I -B packaging\fakedemo\checks\check_package.py `
    --candidate C:\Dev\SmartTrackV2-FakeDemo-Releases\SmartTrackV2-FakeDemo-0.1.0-<sha7> --repo . --commit $commit `
    --zip C:\Dev\SmartTrackV2-FakeDemo-Releases\SmartTrackV2-FakeDemo-0.1.0-<sha7>.zip
```

The checks never launch the client and never connect to a real database (refusal paths use a free loopback port and a temporary state folder). Every check must PASS. Then run `Verify-DEMO.cmd` in the package and follow `OWNER_VERIFICATION_ZH.md`.

## Release order

1. The Owner approves the closure; commit (packaging included); HEAD clean.
2. Build with `--channel release`; run the checks; record the ZIP digest.
3. Owner verification with the built package.
4. Annotated tag on the packaged commit, its message carrying the ZIP name and SHA-256.
