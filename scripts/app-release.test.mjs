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

describe('app-release osSigned emission', () => {
	it('emits osSigned per artifact from Windows and macOS signing flags into app-release.json', () => {
		const dir = mkdtempSync(join(tmpdir(), 'tools-release-'));
		try {
			const v = '2026.12.02';
			const files = sampleFiles(v, '', '-unsigned');
			for (const f of files) writeFileSync(join(dir, f), 'binary');
			const spec = buildReleaseArtifactsSpec(files, dir, v, { winSigned: true, macSigned: false });
			const manifest = buildManifest({
				repo: 'AlUmmahNowTools',
				tag: `v${v}`,
				channel: 'stable',
				notesEn: 'Release notes.',
				notesAr: 'ملاحظات الإصدار.',
				artifacts: spec,
			});

			const winMsi = manifest.artifacts.find((a) => a.platform === 'windows' && a.kind === 'msi');
			const macDmg = manifest.artifacts.find((a) => a.platform === 'macos' && a.kind === 'dmg');
			const linuxDeb = manifest.artifacts.find((a) => a.platform === 'linux' && a.kind === 'deb');
			assert.equal(winMsi?.osSigned, true);
			assert.equal(macDmg?.osSigned, false);
			assert.equal(linuxDeb?.osSigned, true);
		} finally {
			rmSync(dir, { recursive: true, force: true });
		}
	});
});
