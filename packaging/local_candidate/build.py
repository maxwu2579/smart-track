"""Versioned source-free local candidate, not a factory release. Never overwrites output."""
import hashlib
import importlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import zipfile

REPO = Path(__file__).resolve().parents[2]


def run(*args, **kwargs):
    subprocess.run([str(a) for a in args], cwd=REPO, check=True, **kwargs)


def main():
    if len(sys.argv) != 3:
        raise SystemExit('Usage: build.py <new-output-directory> <new-work-directory>')
    out, work = map(lambda x: Path(x).resolve(), sys.argv[1:])
    for module in ('uvicorn', 'fastapi', 'sqlalchemy', 'psycopg', 'openpyxl'):
        importlib.import_module(module)
    out.mkdir(exist_ok=False)
    work.mkdir(exist_ok=False)
    run(sys.executable, '-m', 'PyInstaller', '--noconfirm', '--onedir',
        '--name', 'SmartTrack.Backend', '--distpath', out / 'backend',
        '--workpath', work / 'pyinstaller', '--specpath', work,
        '--paths', REPO / 'backend', '--collect-submodules', 'uvicorn',
        '--collect-submodules', 'sqlalchemy.dialects.postgresql',
        '--hidden-import', 'psycopg_binary',
        REPO / 'packaging/local_candidate/backend_entry.py')
    # A successful freezer exit does not prove the executable can import its dependencies.
    import os
    clean_env = {k: v for k, v in os.environ.items() if not k.upper().startswith(('SMARTTRACK', 'PYTHON'))}
    result = subprocess.run([str(out / 'backend/SmartTrack.Backend/SmartTrack.Backend.exe'), '--self-check'],
        env=clean_env, capture_output=True, text=True, timeout=30)
    if result.returncode:
        raise SystemExit('Frozen backend self-check failed: ' + result.stderr)
    check = json.loads(result.stdout)
    if not check['frozen'] or check['environment'] != 'production' or check['database_configured']:
        raise SystemExit('Frozen backend self-check failed')
    run(REPO / '.dotnet/dotnet.exe', 'publish',
        REPO / 'client/SmartTrack.Client/SmartTrack.Client.csproj',
        '-c', 'Release', '-r', 'win-x86', '--self-contained', 'true',
        '-p:DebugType=None', '-p:DebugSymbols=false', '-o', out / 'client')
    for path in (out / 'client').glob('appsettings.*.json'):
        path.unlink()
    settings = {'SmartTrack': {'ApiBaseUrl': 'http://127.0.0.1:18081',
        'FakeScanEnabled': False}, 'Plc': {'Mode': 'Fake'}, 'Camera': {'Mode': 'Fake'}}
    (out / 'client/appsettings.json').write_text(json.dumps(settings, indent=2), encoding='utf-8')
    shutil.copyfile(REPO / 'packaging/local_candidate/Start-Local.ps1', out / 'Start-Local.ps1')
    shutil.copyfile(REPO / 'packaging/local_candidate/README_ZH.md', out / 'README_ZH.md')
    # SQL is generated offline: no DB connection, Python migration sources stay in the repo.
    with (out / 'schema-new-empty-database.sql').open('wb') as sql:
        subprocess.run([str(REPO / 'backend/.venv/Scripts/python.exe'), '-m', 'alembic',
            'upgrade', 'head', '--sql'], cwd=REPO / 'backend', stdout=sql, check=True)
    # Never distribute source, symbols, developer configs or test files. Refuse rather than silently strip deps.
    forbidden = {'.py', '.pyc', '.pyo', '.cs', '.csproj', '.sln', '.pdb', '.spec', '.env'}
    bad = [str(p.relative_to(out)) for p in out.rglob('*') if p.is_file()
        and (p.suffix.lower() in forbidden or p.name == '.env' or '.git' in p.parts)]
    if bad:
        raise SystemExit('Source/symbol scan failed: ' + ', '.join(bad))
    manifest = {'status': 'PACKAGING CANDIDATE - NOT PRODUCTION READY',
        'source_commit': subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=REPO, text=True).strip(),
        'includes_uncommitted_worktree': True, 'client_rid': 'win-x86',
        'backend_arch': 'win-x64', 'plc': 'Fake', 'camera': 'Fake',
        'production_scan_api': 'NOT IMPLEMENTED', 'database_bundled': False}
    (out / 'manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
    sums = []
    for p in sorted(out.rglob('*')):
        if p.is_file():
            sums.append(hashlib.sha256(p.read_bytes()).hexdigest() + '  ' + p.relative_to(out).as_posix())
    (out / 'SHA256SUMS.txt').write_text('\n'.join(sums) + '\n', encoding='utf-8')
    archive = out.with_suffix('.zip')
    with zipfile.ZipFile(archive, 'x', zipfile.ZIP_DEFLATED) as z:
        for p in out.rglob('*'):
            if p.is_file():
                z.write(p, out.name + '/' + p.relative_to(out).as_posix())
    archive.with_suffix('.zip.sha256').write_text(hashlib.sha256(archive.read_bytes()).hexdigest(), encoding='ascii')
    print('PACKAGED:', archive)


if __name__ == '__main__':
    main()
