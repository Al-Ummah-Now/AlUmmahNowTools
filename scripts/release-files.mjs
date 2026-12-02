#!/usr/bin/env node
/**
 * What each release file is, for app-release.json: release-files.mjs <dist> <version> [--windows-signed true|false] [--macos-signed true|false]
 * prints the spec that `app-release.mjs build --artifacts` reads. A file it doesn't know, or a missing one, fails the release.
 */
import { readdirSync } from 'node:fs';
import { join } from 'node:path';
import { pathToFileURL } from 'node:url';

function parseFlags(argv) {
	let winSigned;
	let macSigned;
	for (let i = 0; i < argv.length; i++) {
		if (argv[i] === '--windows-signed' && argv[i + 1] !== undefined) winSigned = argv[++i] === 'true';
		else if (argv[i] === '--macos-signed' && argv[i + 1] !== undefined) macSigned = argv[++i] === 'true';
	}
	return { winSigned, macSigned };
}

export function buildReleaseArtifactsSpec(files, dist, version, opts = {}) {
	const v = version.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
	const rule = (pattern, platform, arch, kind) => ({ pattern: new RegExp(`^${pattern.replace('V', () => v)}$`), platform, arch, kind });
	const RULES = [
		rule('AlUmmahNow-Tools-Windows-V-x64-update\\.nupkg', 'windows', 'x64', 'velopack-full'),
		rule('AlUmmahNow-Tools-Windows-V-x64-Setup(-unsigned)?\\.exe', 'windows', 'x64', 'exe'),
		rule('AlUmmahNow-Tools-Windows-V-x64(-unsigned)?\\.msi', 'windows', 'x64', 'msi'),
		rule('AlUmmahNow-Tools-Windows-V-x64-portable(-unsigned)?\\.zip', 'windows', 'x64', 'zip'),
		rule('AlUmmahNow-Tools-macOS-V-arm64-update\\.nupkg', 'macos', 'arm64', 'velopack-full'),
		rule('AlUmmahNow-Tools-macOS-V-x64-update\\.nupkg', 'macos', 'x64', 'velopack-full'),
		rule('AlUmmahNow-Tools-macOS-V-arm64(-unsigned)?\\.dmg', 'macos', 'arm64', 'dmg'),
		rule('AlUmmahNow-Tools-macOS-V-x64(-unsigned)?\\.dmg', 'macos', 'x64', 'dmg'),
		rule('AlUmmahNow-Tools-Linux-V-x64\\.tar\\.gz', 'linux', 'x64', 'tar'),
		rule('alummahnow-tools_V_amd64\\.deb', 'linux', 'x64', 'deb'),
	];
	const sorted = files.slice().sort();
	const out = [];
	for (const { pattern, platform, arch, kind } of RULES) {
		const hits = sorted.filter((f) => pattern.test(f));
		if (hits.length !== 1) throw new Error(`${platform} ${arch} ${kind}: ${hits.length} files match ${pattern}`);
		const hit = hits[0];
		let osSigned = true;
		if (platform === 'windows') {
			osSigned = typeof opts.winSigned === 'boolean' ? opts.winSigned : !hit.includes('-unsigned');
		} else if (platform === 'macos') {
			osSigned = typeof opts.macSigned === 'boolean' ? opts.macSigned : !hit.includes('-unsigned');
		}
		out.push({ app: 'tools', platform, arch, kind, osSigned, file: join(dist, hit) });
	}
	const unknown = sorted.filter((f) => !RULES.some((r) => r.pattern.test(f)));
	if (unknown.length) throw new Error(`not a known release file: ${unknown.join(', ')}`);
	return out;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
	const [dist, version, ...rest] = process.argv.slice(2);
	const opts = parseFlags(rest);
	const out = buildReleaseArtifactsSpec(readdirSync(dist), dist, version, opts);
	process.stdout.write(JSON.stringify(out, null, 2) + '\n');
}
