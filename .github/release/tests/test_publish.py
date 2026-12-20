import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest


@unittest.skipUnless(shutil.which('pwsh'), 'Requires PowerShell')
class DraftReleaseTests(unittest.TestCase):
    def create_arguments(self, version):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).resolve().parents[1] / 'publish.ps1', root / 'publish.ps1')
            policy = {'version': version, 'repository': 'example/project', 'packages': []}
            (root / 'policy.json').write_text(json.dumps(policy))
            (root / 'existing-packages.json').write_text('{}')
            (root / 'packages').mkdir()
            (root / '_manifest/spdx_2.2').mkdir(parents=True)
            for name in ('release.json', 'source-inputs.spdx.json', '_manifest/spdx_2.2/manifest.spdx.json'):
                (root / name).write_text('{}')
            bundle = str(root / 'release.json')
            environment = dict(os.environ, RUNNER_TEMP=directory, PROVENANCE_BUNDLE=bundle,
                               BUILD_SBOM_BUNDLE=bundle, SOURCE_SBOM_BUNDLE=bundle)
            # Run the real script with no packages and intercept all external commands.
            command = '''
                function dotnet { throw 'Unexpected package upload' }
                function python3 { $global:LASTEXITCODE = 0 }
                function gh {
                    if ($args[1] -eq 'view') { $global:LASTEXITCODE = 1; return }
                    if ($args[1] -ne 'create') { throw 'Unexpected GitHub command' }
                    ConvertTo-Json -InputObject $args -Compress
                    exit 0
                }
                & ./publish.ps1 -ReleaseDirectory $env:RUNNER_TEMP
            '''
            result = subprocess.run([shutil.which('pwsh'), '-NoProfile', '-Command', command],
                                    cwd=root, env=environment, capture_output=True, text=True, timeout=30)
            self.assertEqual(result.returncode, 0, result.stderr)
            arguments = json.loads(result.stdout)
            self.assertEqual(arguments[:3], ['release', 'create', 'v' + version])
            self.assertIn('--verify-tag', arguments)
            self.assertIn('--draft', arguments)
            self.assertEqual(arguments[arguments.index('--notes-file') + 1], f'docs/releases/{version}.md')
            return arguments

    def test_prerelease_draft_sets_prerelease(self):
        self.assertEqual(self.create_arguments('2.0.0-rc.1').count('--prerelease'), 1)

    def test_stable_draft_omits_prerelease(self):
        self.assertNotIn('--prerelease', self.create_arguments('2.0.0'))
