"""Local reproducible Release build/package. Does not push or create Git tags."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / 'LeagueBackupper.CommandLine/LeagueBackupper.CommandLine.csproj'


def run(arguments, **kwargs):
    subprocess.run([str(a) for a in arguments], check=True, **kwargs)


def smoke(exe):
    """Exercise the actual published executable, not the build output."""
    with tempfile.TemporaryDirectory(prefix='lb-release-smoke-') as temporary:
        work = Path(temporary)
        source = work / 'source'
        source.mkdir()
        shutil.copy2(exe, source / 'League of Legends.exe')
        (source / 'small.bin').write_bytes(bytes(range(256)) * 17)
        (source / 'duplicate.bin').write_bytes((source / 'small.bin').read_bytes())
        (source / 'empty.bin').write_bytes(b'')
        repo, output = work / 'repo', work / 'output'
        run([exe, 'backup', '-g', source, '-r', repo, '--stats-file', work / 'backup.json'], cwd=work)
        report = json.loads((work / 'backup.json').read_text(encoding='utf-8-sig'))
        if report['Status'] != 'success':
            raise RuntimeError('Published backup did not succeed')
        version = json.loads((repo / 'info.json').read_text(encoding='utf-8-sig'))['PatchVersions'][0]
        run([exe, 'extract', '--repo-folder', repo, '-v', version, '-o', output, '--cache-gib', '0', '--no-stats'], cwd=work)
        # Check overwrite truncation with the batch path, and that --no-stats creates no report.
        (output / 'small.bin').write_bytes(bytes(100000))
        disabled = work / 'disabled.json'
        run([exe, 'extract', '-r', repo, '-v', version, '-o', output, '--cache-gib', '2', '--no-stats', '--stats-file', disabled], cwd=work)
        if disabled.exists():
            raise RuntimeError('--no-stats unexpectedly produced a performance report')
        for file in source.iterdir():
            if file.read_bytes() != (output / file.name).read_bytes():
                raise RuntimeError('Published extraction bytes differ: ' + file.name)
        run([exe, 'extract', '-r', repo, '-v', version, '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        failure = subprocess.run([str(exe), 'backup', '-g', str(work / 'missing'), '-r', str(work / 'failed'), '--no-stats'], cwd=work)
        if failure.returncode != 1:
            raise RuntimeError('Backup errors must return exit code 1')
        help_result = subprocess.run([str(exe), '--help'], cwd=work, capture_output=True, text=True, encoding='utf-8', errors='replace')
        help_text = help_result.stdout + help_result.stderr
        for command in ['optimize-repository', 'analyze-layout', 'materialize-layout']:
            if command not in help_text:
                raise RuntimeError('Explicit experimental command missing: ' + command)
        if (repo / 'pack-format.json').exists() or list(repo.glob('*.incomplete-*')):
            raise RuntimeError('Ordinary ZIP commands unexpectedly created Pack artifacts')
        # Experiment commands may exist, but Pack extraction requires explicit opt-in.
        pack = work / 'pack-gate'
        pack.mkdir()
        (pack / 'pack-format.json').write_text('{"Format":"LeagueBackupper.Pack","Version":1}', encoding='utf-8')
        rejected = subprocess.run([str(exe), 'extract', '-r', str(pack), '-v', version,
                                   '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        if rejected.returncode != 1:
            raise RuntimeError('Pack must remain disabled without --experimental-pack')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--self-contained', action='store_true', help='Bundle the .NET runtime (requires runtime pack restore).')
    args = parser.parse_args()
    if sys.platform != 'win32':
        parser.error('This release smoke runner targets Windows x64.')
    version = ET.parse(PROJECT).findtext('./PropertyGroup/Ver')
    flavor = 'self-contained' if args.self_contained else 'framework-dependent'
    name = f'LeagueBackupper-{version}-win-x64-{flavor}'
    artifacts = ROOT / 'artifacts'
    artifacts.mkdir(exist_ok=True)
    destination = artifacts / name
    archive_path = artifacts / (name + '.zip')
    if destination.exists() or archive_path.exists():
        raise FileExistsError('Release output already exists; choose/archive previous artifacts explicitly. No overwrite performed.')
    run(['dotnet', 'build', ROOT / 'LeagueBackupper.sln', '-c', 'Release', '--nologo', '--tl:off'])
    run(['dotnet', 'test', ROOT / 'Test/Test.csproj', '-c', 'Release', '--no-build', '--no-restore',
         '--filter', 'FullyQualifiedName!~ClientUtilityTest', '--nologo', '--tl:off'])
    # The excluded legacy test renames an external directory; never run it in packaging.
    with tempfile.TemporaryDirectory(prefix='lb-publish-', dir=artifacts) as temporary:
        staging = Path(temporary)
        command = ['dotnet', 'publish', PROJECT, '-c', 'Release', '--nologo', '--tl:off', '-o', staging,
                   '-p:PublishTrimmed=false', '-p:PublishSingleFile=false']
        if args.self_contained:
            command.extend(['-r', 'win-x64', '--self-contained', 'true'])
        else:
            command.extend(['--self-contained', 'false'])
        run(command)
        smoke(staging / 'LeagueBackupper.CommandLine.exe')
        for document in ['README.md', 'RELEASE-NOTES-1.4.0.md', 'PERFORMANCE-DIAGNOSTICS.md', 'PACK-FORMAT.md', 'BACKUP-PERFORMANCE.md',
                         'REPOSITORY-OPTIMIZER.md', 'LAYOUT-EXPERIMENT.md', 'optimize-settings.example.json']:
            shutil.copy2(ROOT / document, staging / document)
        commit = subprocess.check_output(['git.exe', '-C', str(ROOT), 'rev-parse', 'HEAD'], text=True).strip()
        dirty = bool(subprocess.check_output(['git.exe', '-C', str(ROOT), 'status', '--porcelain'], text=True).strip())
        metadata = {'Version': version, 'Runtime': 'net11.0', 'Platform': 'win-x64', 'SelfContained': args.self_contained,
                    'Commit': commit, 'WorkingTreeDirty': dirty, 'Validation': 'Release unit tests + published executable smoke passed',
                    'ScaleLimitations': 'No 200-300 GiB capacity/growth benchmark performed.'}
        (staging / 'release-manifest.json').write_text(json.dumps(metadata, indent=2), encoding='utf-8')
        staging.rename(destination)
    with zipfile.ZipFile(archive_path, 'x', compression=zipfile.ZIP_DEFLATED) as archive:
        for file in sorted(destination.rglob('*')):
            if file.is_file():
                archive.write(file, Path(name) / file.relative_to(destination))
    with archive_path.open('rb') as file:
        checksum = hashlib.file_digest(file, 'sha256').hexdigest()
    archive_path.with_suffix('.zip.sha256').write_text(checksum + '  ' + archive_path.name + '\n', encoding='ascii')
    print(f'Package: {archive_path}\nSHA256: {checksum}')


if __name__ == '__main__':
    main()