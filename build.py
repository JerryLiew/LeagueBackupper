"""Local Release build/package for LeagueBackupper CLI and Desktop UI. Does not push or create Git tags."""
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
CLI_PROJECT = ROOT / 'LeagueBackupper.CommandLine/LeagueBackupper.CommandLine.csproj'
UI_PROJECT = ROOT / 'LeagueBackupper.UI/LeagueBackupper.UI.csproj'

FORBIDDEN_PACKAGE_TOKENS = ('monolith', 'paidterms', 'settings.xml', '.incomplete', 'backup.lock', '.vsix')

UI_REQUIRED_FILES = [
    'CommunityToolkit.Diagnostics.dll',
    'libSkiaSharp.dll',
    'libHarfBuzzSharp.dll',
    'BCnEncoder.dll',
    'LeagueToolkit.dll',
    'Licenses/BCnEncoder.txt',
]


def run(arguments, **kwargs):
    subprocess.run([str(a) for a in arguments], check=True, **kwargs)


def product_version_of(binary_path):
    return subprocess.check_output(
        [
            'powershell.exe', '-NoProfile', '-NonInteractive', '-Command',
            f"(Get-Item -LiteralPath '{binary_path}').VersionInfo.ProductVersion",
        ],
        text=True,
    ).strip()


def verify_common_layout(staging, app_name, expected_version, self_contained, single_file=False):
    exts = ('exe',) if single_file else ('exe', 'dll')
    for ext in exts:
        binary = staging / f'{app_name}.{ext}'
        if not binary.exists():
            raise RuntimeError(f'Missing published binary: {binary}')
        actual = product_version_of(binary)
        if actual != expected_version:
            raise RuntimeError(f'ProductVersion mismatch for {binary.name}: expected {expected_version}, got {actual}')
    if single_file:
        if (staging / f'{app_name}.dll').exists() or (staging / 'coreclr.dll').exists():
            raise RuntimeError(f'Single-file publish unexpectedly emitted loose runtime/app DLLs in {staging}')
    elif self_contained and not (staging / 'coreclr.dll').exists():
        raise RuntimeError(f'Self-contained publish missing coreclr.dll in {staging}')
    for required in ('LICENSE', 'THIRD-PARTY-NOTICES.md'):
        if not (staging / required).exists():
            raise RuntimeError(f'Missing required notice file: {required}')
    for file in staging.rglob('*'):
        if not file.is_file():
            continue
        rel = file.relative_to(staging).as_posix().lower()
        for token in FORBIDDEN_PACKAGE_TOKENS:
            if token in rel:
                raise RuntimeError(f'Forbidden file in release package: {rel}')


def smoke_cli(exe):
    """Exercise the actual published CLI executable, not the build output."""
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
        second_binary = exe.parent / 'LeagueBackupper.Core.dll'
        if not second_binary.exists():
            second_binary = ROOT / 'LeagueBackupper.Core/bin/Release/net11.0/LeagueBackupper.Core.dll'
        shutil.copy2(second_binary, source / 'League of Legends.exe')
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


def write_zip_and_sha256(unpacked_dir, archive_path, package_name):
    with zipfile.ZipFile(archive_path, 'x', compression=zipfile.ZIP_DEFLATED) as archive:
        for file in sorted(unpacked_dir.rglob('*')):
            if file.is_file():
                archive.write(file, Path(package_name) / file.relative_to(unpacked_dir))
    with zipfile.ZipFile(archive_path) as archive:
        bad = archive.testzip()
        if bad is not None:
            raise RuntimeError(f'Corrupt entry in archive {archive_path.name}: {bad}')
    with archive_path.open('rb') as file:
        checksum = hashlib.file_digest(file, 'sha256').hexdigest()
    archive_path.with_suffix('.zip.sha256').write_text(checksum + '  ' + archive_path.name + '\n', encoding='ascii')
    return checksum


def package_name_for(target, product_version, flavor, single_file):
    prefix = 'LeagueBackupper' if target == 'cli' else 'LeagueBackupper.UI'
    single_suffix = '-single-file' if single_file else ''
    return f'{prefix}-{product_version}-win-x64-{flavor}{single_suffix}'


def build_package(target, base_version, product_version, suffix, flavor, single_file, trimmed, output_root, commit, dirty):
    self_contained = (flavor == 'self-contained')
    package_name = package_name_for(target, product_version, flavor, single_file)
    flavor_root = output_root / product_version / flavor
    packages_dir = flavor_root / 'packages'
    unpacked_root = flavor_root / 'unpacked'
    packages_dir.mkdir(parents=True, exist_ok=True)
    unpacked_root.mkdir(parents=True, exist_ok=True)

    destination = unpacked_root / package_name
    archive_path = packages_dir / (package_name + '.zip')
    checksum_path = archive_path.with_suffix('.zip.sha256')
    if destination.exists() or archive_path.exists() or checksum_path.exists():
        raise FileExistsError(
            f'Release output already exists for {package_name} under {flavor_root}; '
            'choose/archive previous artifacts explicitly. No overwrite performed.'
        )

    project = CLI_PROJECT if target == 'cli' else UI_PROJECT
    app_name = 'LeagueBackupper.CommandLine' if target == 'cli' else 'LeagueBackupper.UI'

    with tempfile.TemporaryDirectory(prefix=f'lb-publish-{target}-', dir=unpacked_root) as temporary:
        staging = Path(temporary)
        command = [
            'dotnet', 'publish', project, '-c', 'Release', '--nologo', '--tl:off',
            '-o', staging, '-r', 'win-x64',
            '--self-contained', str(self_contained).lower(),
            '-p:PublishTrimmed=' + str(trimmed).lower(),
            '-p:PublishSingleFile=' + str(single_file).lower(),
            '-p:DebugType=None',
            '-p:DebugSymbols=false',
            '-p:AllowedReferenceRelatedFileExtensions=none',
        ]
        if single_file:
            command.append('-p:IncludeNativeLibrariesForSelfExtract=true')
        if target == 'ui':
            command.append('-p:MonolithDebug=false')
        if suffix:
            command.append('-p:Suffix=' + suffix)
        run(command)

        for pdb in staging.rglob('*.pdb'):
            pdb.unlink()

        if target == 'cli':
            smoke_cli(staging / 'LeagueBackupper.CommandLine.exe')
            if not (staging / 'licenses/Apache-2.0.txt').exists():
                raise RuntimeError('CLI publish missing licenses/Apache-2.0.txt')
            runtime = 'net11.0'
            validation = 'Filtered Release unit tests + published CLI executable smoke passed'
        else:
            for required in UI_REQUIRED_FILES:
                if not (staging / required).exists():
                    raise RuntimeError(f'UI publish missing required file: {required}')
            runtime = 'net11.0-windows'
            validation = 'Filtered Release unit tests + published UI binary/dependency/license verification passed (no interactive GUI smoke in build.py)'

        verify_common_layout(staging, app_name, product_version, self_contained, single_file=single_file)
        staging.rename(destination)

    checksum = write_zip_and_sha256(destination, archive_path, package_name)
    metadata = {
        'Version': product_version,
        'Target': target,
        'Runtime': runtime,
        'Platform': 'win-x64',
        'SelfContained': self_contained,
        'SingleFile': single_file,
        'Trimmed': trimmed,
        'Commit': commit,
        'WorkingTreeDirty': dirty,
        'Archive': archive_path.name,
        'Sha256': checksum,
        'Validation': validation,
        'ScaleLimitations': 'No 200-300 GiB capacity/growth benchmark performed.',
    }
    (packages_dir / f'{package_name}.manifest.json').write_text(json.dumps(metadata, indent=2), encoding='utf-8')
    return archive_path, archive_path.stat().st_size, checksum


def main():
    parser = argparse.ArgumentParser(
        description=__doc__,
        epilog=(
            'Examples:\n'
            '  python build.py                                  # Build self-contained CLI + UI (default)\n'
            '  python build.py --target ui                      # Build self-contained UI only\n'
            '  python build.py --flavor framework-dependent     # Build framework-dependent CLI + UI\n'
            '  python build.py --flavor both --suffix rc.1      # Build both flavors for 2.0.0-rc.1\n'
        ),
        formatter_class=argparse.RawDescriptionHelpFormatter,
    )
    parser.add_argument(
        '--target',
        choices=['all', 'cli', 'ui'],
        default='all',
        help='Which application(s) to package (default: all).',
    )
    parser.add_argument(
        '--flavor',
        choices=['self-contained', 'framework-dependent', 'both'],
        default=None,
        help='Runtime packaging mode (default: self-contained).',
    )
    parser.add_argument(
        '--self-contained',
        action='store_true',
        help='Backward-compatible alias for --flavor self-contained.',
    )
    parser.add_argument(
        '--no-cli-single-file',
        action='store_true',
        help='Disable PublishSingleFile for self-contained CLI (default: single-file enabled for self-contained CLI).',
    )
    parser.add_argument(
        '--no-trim',
        action='store_true',
        help='Disable PublishTrimmed for self-contained CLI (default: trimmed enabled for self-contained CLI).',
    )
    parser.add_argument(
        '--suffix',
        default='',
        help='Product version suffix for release candidates, e.g. rc.1 (produces 2.0.0-rc.1).',
    )
    parser.add_argument(
        '--output-dir',
        default=str(ROOT / 'artifacts' / 'releases'),
        help='Base output directory (default: artifacts/releases).',
    )
    args = parser.parse_args()

    if sys.platform != 'win32':
        parser.error('This release build script targets Windows x64.')

    if args.flavor is None:
        flavor_choice = 'self-contained'
    else:
        flavor_choice = args.flavor
        if args.self_contained and flavor_choice != 'self-contained':
            parser.error('Cannot combine --self-contained with a different --flavor.')

    targets = ['cli', 'ui'] if args.target == 'all' else [args.target]
    flavors = ['self-contained', 'framework-dependent'] if flavor_choice == 'both' else [flavor_choice]

    cli_version = ET.parse(CLI_PROJECT).findtext('./PropertyGroup/Ver')
    ui_version = ET.parse(UI_PROJECT).findtext('./PropertyGroup/Ver')
    if args.target == 'all' and cli_version != ui_version:
        raise RuntimeError(f'Project <Ver> mismatch: CLI={cli_version}, UI={ui_version}')
    base_version = cli_version if 'cli' in targets else ui_version

    suffix = args.suffix.lstrip('-')
    product_version = base_version + ('-' + suffix if suffix else '')
    output_root = Path(args.output_dir).resolve()

    # Fail fast before building/testing if any requested output already exists.
    plan = []
    for flavor in flavors:
        for target in targets:
            single_file = (target == 'cli' and flavor == 'self-contained' and not args.no_cli_single_file)
            trimmed = (target == 'cli' and flavor == 'self-contained' and not args.no_trim)
            package_name = package_name_for(target, product_version, flavor, single_file)
            flavor_root = output_root / product_version / flavor
            existing = [
                p for p in (
                    flavor_root / 'unpacked' / package_name,
                    flavor_root / 'packages' / (package_name + '.zip'),
                    flavor_root / 'packages' / (package_name + '.zip.sha256'),
                )
                if p.exists()
            ]
            if existing:
                raise FileExistsError(
                    f'Release output already exists: {existing[0]}; '
                    'choose/archive previous artifacts explicitly. No overwrite performed.'
                )
            plan.append((target, flavor, single_file, trimmed))

    run(['dotnet', 'build', ROOT / 'LeagueBackupper.sln', '-c', 'Release', '--nologo', '--tl:off'])
    # The excluded legacy test renames an external directory; never run it in packaging.
    run([
        'dotnet', 'test', ROOT / 'Test/Test.csproj', '-c', 'Release', '--no-build', '--no-restore',
        '--filter', 'FullyQualifiedName!~ClientUtilityTest', '--nologo', '--tl:off',
    ])

    commit = subprocess.check_output(['git.exe', '-C', str(ROOT), 'rev-parse', 'HEAD'], text=True).strip()
    dirty = bool(subprocess.check_output(['git.exe', '-C', str(ROOT), 'status', '--porcelain'], text=True).strip())

    results = []
    for target, flavor, single_file, trimmed in plan:
        results.append(build_package(target, base_version, product_version, suffix, flavor, single_file, trimmed, output_root, commit, dirty))

    print('\n=== Release Packages Summary ===')
    for archive_path, size, checksum in results:
        print(f'Package: {archive_path} ({size:,} bytes)\nSHA256:  {checksum}')


if __name__ == '__main__':
    main()
