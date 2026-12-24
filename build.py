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
        before_stats = (repo / 'info.json').read_bytes()
        storage_report = work / 'storage-report.json'
        run([exe, 'repository-stats', '-r', repo, '--output', storage_report], cwd=work)
        storage = json.loads(storage_report.read_text(encoding='utf-8-sig'))
        cached_storage = json.loads(before_stats.decode('utf-8-sig'))['StorageStatistics']
        original_bytes = sum(file.stat().st_size for file in source.iterdir())
        for result in [storage, cached_storage]:
            if result['OriginalBytes'] != original_bytes or result['Versions'][version]['WithinVersionReusedBytes'] != 4352:
                raise RuntimeError('Storage statistics do not match duplicate-file fixture')
        if before_stats != (repo / 'info.json').read_bytes():
            raise RuntimeError('Read-only statistics command modified info.json')
        refused_stats = subprocess.run([str(exe), 'repository-stats', '-r', str(repo), '--output', str(repo / 'forbidden.json')], cwd=work)
        if refused_stats.returncode != 1 or (repo / 'forbidden.json').exists():
            raise RuntimeError('Statistics report inside repository must be rejected')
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
                raise RuntimeError('Release command missing: ' + command)
        if not (repo / 'pack-format.json').exists() or not list((repo / 'data').glob('*.lbp')):
            raise RuntimeError('Default backup did not create Pack storage')
        if list((repo / 'data').glob('*.zip')) or list((repo / 'data').glob('*.incomplete-*')):
            raise RuntimeError('Default backup created ZIP or incomplete data')
        run([exe, 'verify-repository', '-r', repo, '--verify-payload'], cwd=work)
        optimized = work / 'optimized'
        run([exe, 'optimize-repository', '--source', repo, '--destination', optimized, '--no-stats'], cwd=work)
        run([exe, 'extract', '-r', optimized, '-v', version, '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        # A managed library supplies a second product version without touching real clients.
        shutil.copy2(exe.parent / 'LeagueBackupper.Core.dll', source / 'League of Legends.exe')
        (source / 'added.bin').write_bytes(b'new incremental Pack payload')
        run([exe, 'backup', '-g', source, '-r', optimized, '--no-stats'], cwd=work)
        versions = json.loads((optimized / 'info.json').read_text(encoding='utf-8-sig'))['PatchVersions']
        if len(json.loads((optimized / 'info.json').read_text(encoding='utf-8-sig'))['StorageStatistics']['Versions']) != 2:
            raise RuntimeError('--no-stats must not disable persistent storage statistics')
        if len(versions) != 2 or versions[0] != version:
            raise RuntimeError('Published incremental backup did not append a second version')
        for item in versions:
            run([exe, 'extract', '-r', optimized, '-v', item, '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        incremental_output = work / 'incremental-output'
        run([exe, 'extract', '-r', optimized, '-v', versions[-1], '-o', incremental_output,
             '--cache-gib', '2', '--no-stats'], cwd=work)
        for file in source.iterdir():
            if file.read_bytes() != (incremental_output / file.name).read_bytes():
                raise RuntimeError('Published incremental extraction bytes differ: ' + file.name)
        # Construct an isolated 1.x ZIP fixture; never mutate a real repository.
        legacy_source = work / 'legacy-source'
        for directory in ['data', 'patches', 'chunksinfo']:
            (legacy_source / directory).mkdir(parents=True)
        legacy_version = 'legacy-20'
        payloads = {'file.bin': b'legacy content', 'empty.bin': b'', 'duplicate.bin': b'legacy content'}
        patch_files, definitions, unique = [], [], {}
        for filename, payload in payloads.items():
            digest = hashlib.md5(payload).hexdigest()
            patch_files.append({'Filename': filename, 'Length': len(payload), 'Hash': digest, 'PatchVersion': legacy_version})
            definitions.append({'FileHash': digest, 'Length': len(payload),
                                'Chunks': [{'Hash': digest, 'Length': len(payload), 'Offset': 0}]})
            unique[digest] = payload
        (legacy_source / 'info.json').write_text(json.dumps({'Version': '1.0.0.0', 'PatchVersions': [legacy_version]}), encoding='utf-8')
        (legacy_source / 'patches' / (legacy_version + '.json')).write_text(json.dumps({'PatchVersion': legacy_version, 'PatchFiles': patch_files}), encoding='utf-8')
        (legacy_source / 'chunksinfo' / (legacy_version + '.json')).write_text(json.dumps(definitions), encoding='utf-8')
        with zipfile.ZipFile(legacy_source / 'data' / 'legacy.zip', 'x', compression=zipfile.ZIP_DEFLATED) as archive:
            for digest, payload in unique.items():
                archive.writestr(digest, payload)
        original_legacy = {str(file.relative_to(legacy_source)): file.read_bytes() for file in legacy_source.rglob('*') if file.is_file()}
        for reorder in [False, True]:
            converted = work / ('converted-optimized' if reorder else 'converted')
            arguments = [exe, 'convert-repository', '--source', legacy_source, '--destination', converted,
                         '--cache-gib', '1', '--no-stats']
            if reorder:
                arguments.append('--optimize')
            run(arguments, cwd=work)
            if not json.loads((converted / 'info.json').read_text(encoding='utf-8-sig')).get('StorageStatistics'):
                raise RuntimeError('Conversion did not persist storage statistics')
            run([exe, 'extract', '-r', converted, '-v', legacy_version, '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
            converted_output = work / ('converted-output-' + str(reorder))
            run([exe, 'extract', '-r', converted, '-v', legacy_version, '-o', converted_output, '--cache-gib', '0', '--no-stats'], cwd=work)
            for filename, payload in payloads.items():
                if (converted_output / filename).read_bytes() != payload:
                    raise RuntimeError('Converted legacy bytes differ: ' + filename)
        if original_legacy != {str(file.relative_to(legacy_source)): file.read_bytes() for file in legacy_source.rglob('*') if file.is_file()}:
            raise RuntimeError('Conversion modified the legacy source')
        invalid_conversion = subprocess.run([str(exe), 'convert-repository', '--source', str(legacy_source),
                                             '--destination', str(legacy_source / 'nested'), '--no-stats'], cwd=work)
        if invalid_conversion.returncode != 1 or (legacy_source / 'nested').exists():
            raise RuntimeError('Nested conversion must fail without creating output')
        corrupted = work / 'corrupted'
        shutil.copytree(repo, corrupted)
        with next((corrupted / 'data').glob('*.lbp')).open('r+b') as file:
            file.seek(16)
            value = file.read(1)
            file.seek(16)
            file.write(bytes([value[0] ^ 1]))
        failed_validation = subprocess.run([str(exe), 'extract', '-r', str(corrupted), '-v', version,
                                            '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        if failed_validation.returncode != 1:
            raise RuntimeError('Corrupt Pack validation must fail with exit code 1')
        # Unmarked/legacy ZIP repositories must not silently select another backend.
        legacy = work / 'legacy-gate'
        legacy.mkdir()
        (legacy / 'info.json').write_text((repo / 'info.json').read_text(encoding='utf-8-sig'), encoding='utf-8')
        rejected = subprocess.run([str(exe), 'extract', '-r', str(legacy), '-v', version,
                                   '--validate-only', '--cache-gib', '0', '--no-stats'], cwd=work)
        if rejected.returncode != 1:
            raise RuntimeError('Unmarked/ZIP extraction must fail without modifying the repository')
        rejected = subprocess.run([str(exe), 'backup', '-g', str(source), '-r', str(legacy), '--no-stats'], cwd=work)
        if rejected.returncode != 1 or (legacy / 'pack-format.json').exists():
            raise RuntimeError('ZIP/unmarked backup must be rejected without in-place conversion')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--self-contained', action='store_true', help='Bundle the .NET runtime (requires runtime pack restore).')
    parser.add_argument('--suffix', default='', help='Product version suffix for release candidates, e.g. rc.1 (produces 2.0.0-rc.1).')
    args = parser.parse_args()
    if sys.platform != 'win32':
        parser.error('This release smoke runner targets Windows x64.')
    version = ET.parse(PROJECT).findtext('./PropertyGroup/Ver')
    suffix = args.suffix.lstrip('-')
    product_version = version + ('-' + suffix if suffix else '')
    flavor = 'self-contained' if args.self_contained else 'framework-dependent'
    name = f'LeagueBackupper-{product_version}-win-x64-{flavor}'
    artifacts = ROOT / 'artifacts'
    artifacts.mkdir(exist_ok=True)
    destination = artifacts / name
    archive_path = artifacts / (name + '.zip')
    if destination.exists() or archive_path.exists() or archive_path.with_suffix('.zip.sha256').exists():
        raise FileExistsError('Release output already exists; choose/archive previous artifacts explicitly. No overwrite performed.')
    run(['dotnet', 'build', ROOT / 'LeagueBackupper.sln', '-c', 'Release', '--nologo', '--tl:off'])
    run(['dotnet', 'test', ROOT / 'Test/Test.csproj', '-c', 'Release', '--no-build', '--no-restore',
         '--filter', 'FullyQualifiedName!~ClientUtilityTest', '--nologo', '--tl:off'])
    # The excluded legacy test renames an external directory; never run it in packaging.
    with tempfile.TemporaryDirectory(prefix='lb-publish-', dir=artifacts) as temporary:
        staging = Path(temporary)
        command = ['dotnet', 'publish', PROJECT, '-c', 'Release', '--nologo', '--tl:off', '-o', staging,
                   '-p:PublishTrimmed=false', '-p:PublishSingleFile=false']
        if suffix:
            command.append('-p:Suffix=' + suffix)
        command.extend(['-r', 'win-x64', '--self-contained', str(args.self_contained).lower()])
        run(command)
        smoke(staging / 'LeagueBackupper.CommandLine.exe')
        for document in ['README.md', 'README.en.md', 'screenshot-en.png', 'screenshot-zh.png', f'RELEASE-NOTES-{version}.md', 'PERFORMANCE-DIAGNOSTICS.md', 'PACK-FORMAT.md', 'REPOSITORY-CONVERSION.md', 'STORAGE-STATISTICS.md', 'BACKUP-PERFORMANCE.md',
                         'REPOSITORY-OPTIMIZER.md', 'LAYOUT-EXPERIMENT.md', 'optimize-settings.example.json']:
            shutil.copy2(ROOT / document, staging / document)
        commit = subprocess.check_output(['git.exe', '-C', str(ROOT), 'rev-parse', 'HEAD'], text=True).strip()
        dirty = bool(subprocess.check_output(['git.exe', '-C', str(ROOT), 'status', '--porcelain'], text=True).strip())
        metadata = {'Version': product_version, 'Runtime': 'net11.0', 'Platform': 'win-x64', 'SelfContained': args.self_contained,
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