import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET


class ReleaseMetadataTests(unittest.TestCase):
    def test_workflow_notes_tag_and_package_versions_match_the_active_policy(self):
        root = Path(__file__).resolve().parents[3]
        policy = json.loads((root / '.github/release/policy.json').read_text())
        version = policy['version']
        notes = f'docs/releases/{version}.md'
        workflow = (root / '.github/workflows/publish.yaml').read_text()
        self.assertTrue((root / notes).is_file())
        self.assertIn(notes, [line.strip() for line in workflow.splitlines()])
        self.assertIn(f'gh release edit v{version} ', workflow)
        self.assertEqual(ET.parse(root / 'src/Directory.Build.props').findtext('.//Version'), version)
        references = ET.parse(root / 'Directory.Packages.props').findall('.//PackageVersion')
        versions = {item.get('Include'): item.get('Version') for item in references}
        for package in policy['packages']:
            self.assertEqual(versions[package], version)


@unittest.skipUnless(shutil.which('pwsh') and os.name != 'nt', 'Requires PowerShell and POSIX command fixtures')
class ReleaseKindTests(unittest.TestCase):
    def run_publisher(self, version, existing=None, packages=()):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copy(Path(__file__).resolve().parents[1] / 'publish.ps1', root)
            policy = {'version': version, 'repository': 'example/fixture', 'packages': packages}
            (root / 'policy.json').write_text(json.dumps(policy))
            (root / 'packages').mkdir()
            (root / '_manifest/spdx_2.2').mkdir(parents=True)
            for name in ['release.json', 'source-inputs.spdx.json', '_manifest/spdx_2.2/manifest.spdx.json']:
                (root / name).write_text('{}')
            (root / 'python3').write_text('#!/bin/sh\nif [ "$3" = "$RUNNER_TEMP/existing-packages.json" ]; then echo "{}" > "$3"; fi\n')
            (root / 'dotnet').write_text('#!/bin/sh\nexit 99\n')
            (root / 'gh').write_text(f'''#!{sys.executable}
import json
from pathlib import Path
import sys

command = sys.argv[1:3]
if command == ['release', 'view']:
    if '--json' not in sys.argv:
        sys.exit({int(existing is None)})
    prerelease = {existing!r}
    if prerelease is None:
        prerelease = '--prerelease' in json.loads(Path('create.json').read_text())
    print(json.dumps({{'assets': [], 'isPrerelease': prerelease}}))
elif command == ['release', 'create']:
    Path('create.json').write_text(json.dumps(sys.argv[1:]))
elif command != ['release', 'upload']:
    raise SystemExit('Unexpected command')
''')
            for name in ['gh', 'python3', 'dotnet']:
                (root / name).chmod(0o700)
            bundle = str(root / 'release.json')
            environment = dict(os.environ, PATH=str(root) + os.pathsep + os.environ['PATH'],
                               RUNNER_TEMP=str(root), PROVENANCE_BUNDLE=bundle,
                               BUILD_SBOM_BUNDLE=bundle, SOURCE_SBOM_BUNDLE=bundle)
            result = subprocess.run([shutil.which('pwsh'), '-NoProfile', '-File', str(root / 'publish.ps1'),
                                     '-ReleaseDirectory', str(root)], cwd=root, env=environment,
                                    capture_output=True, text=True, timeout=30)
            capture = root / 'create.json'
            return result, json.loads(capture.read_text()) if capture.exists() else None

    def test_only_prerelease_versions_set_the_prerelease_flag(self):
        for version, prerelease in [('1.0.0', False), ('1.0.0-rc.3', True)]:
            with self.subTest(version=version):
                result, args = self.run_publisher(version)
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertEqual(args[:3], ['release', 'create', 'v' + version])
                self.assertIn('--verify-tag', args)
                self.assertIn('--draft', args)
                self.assertEqual('--prerelease' in args, prerelease)
                self.assertEqual(args[args.index('--notes-file') + 1], f'docs/releases/{version}.md')

    def test_retry_accepts_a_matching_draft_without_creating_another(self):
        result, args = self.run_publisher('1.0.0', existing=False)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone(args)

    def test_retry_rejects_a_prerelease_draft_before_pushing_stable_packages(self):
        result, args = self.run_publisher('1.0.0', existing=True, packages=['Fixture'])
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('prerelease status does not match', result.stderr)
        self.assertIsNone(args)
