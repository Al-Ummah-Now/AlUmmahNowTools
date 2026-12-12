import { describe, it } from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { buildManifest } from './app-release.mjs';
import { buildReleaseArtifactsSpec } from './release-files.mjs';

function sampleFiles(v, winSuffix = '-unsigned', macSuffix = '-unsigned') {
	return [
		`AlUmmahNow-Tools-Windows-${v}-x64-update.nupkg`,
		`AlUmmahNow-Tools-Windows-${v}-x64-Setup${winSuffix}.exe`,
		`AlUmmahNow-Tools-Windows-${v}-x64${winSuffix}.msi`,
		`AlUmmahNow-Tools-Windows-${v}-x64-portable${winSuffix}.zip`,
		`AlUmmahNow-Tools-macOS-${v}-arm64-update.nupkg`,
		`AlUmmahNow-Tools-macOS-${v}-x64-update.nupkg`,
		`AlUmmahNow-Tools-macOS-${v}-arm64${macSuffix}.dmg`,
		`AlUmmahNow-Tools-macOS-${v}-x64${macSuffix}.dmg`,
		`AlUmmahNow-Tools-Linux-${v}-x64.tar.gz`,
		`alummahnow-tools_${v}_amd64.deb`,
	];
}

describe('app-release compatibility', () => {
	it('emits only schema-1 artifact fields for installed updaters', () => {
		const dir = mkdtempSync(join(tmpdir(), 'tools-release-'));
		try {
			const v = '2026.12.02';
			const files = sampleFiles(v, '', '-unsigned');
			for (const f of files) writeFileSync(join(dir, f), 'binary');
			const spec = buildReleaseArtifactsSpec(files, dir, v);
			const manifest = buildManifest({
				repo: 'AlUmmahNowTools',
				tag: `v${v}`,
				channel: 'stable',
				notesEn: 'Release notes.',
				notesAr: 'ملاحظات الإصدار.',
				artifacts: spec,
			});

			assert.equal(manifest.artifacts.length, files.length);
			for (const artifact of manifest.artifacts) {
				assert.deepEqual(Object.keys(artifact).sort(), ['app', 'arch', 'kind', 'platform', 'sha256', 'size', 'url']);
			}
		} finally {
			rmSync(dir, { recursive: true, force: true });
		}
	});
});
