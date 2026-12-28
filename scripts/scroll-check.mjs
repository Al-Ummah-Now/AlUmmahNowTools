#!/usr/bin/env node
/**
 * No scroll bar covers anything (the owner's report 2026-12-28: the New channel dialog's bar was drawn over the form), and no
 * text in a dialog is wider than its place (the same dialog cut the owner's email in the middle of a letter). Starts the
 * app's demo mode with each dialog and page open, in a short, a narrow and a normal window, in English and Arabic. The app
 * measures itself (Shell/DemoScroll.cs) and renders a picture. Nothing is sent to any server.
 * Usage: scroll-check.mjs <exe> <pictures dir> [name filter]
 */
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';

const [exe, out, filter] = process.argv.slice(2);
mkdirSync(out, { recursive: true });
const SHORT = '900x480', NARROW = '420x620', TALL = '420x900', NORMAL = '1280x800';
const importing = (dialog, more = {}) => ({ TOOLS_DEMO_PAGE: 'import', TOOLS_DEMO_IMPORT_DIALOG: dialog, ...more });
const asked = (dialog, page = 'dashboard') => ({ TOOLS_DEMO_PAGE: page, TOOLS_DEMO_DIALOG: dialog, TOOLS_DEMO_SCANNER: '1' });
const owner = (state) => importing('channel', { TOOLS_DEMO_IMPORT_CHANNEL: 'filled', TOOLS_DEMO_ROLE: 'super_admin', TOOLS_DEMO_IMPORT_OWNER: state });
const channel = importing('channel', { TOOLS_DEMO_IMPORT_CHANNEL: 'filled', TOOLS_DEMO_ROLE: 'super_admin' });

/** name, what the app opens, the windows it opens in; `scrolls`: the windows where there must be a bar. */
const DIALOGS = [
	['new-channel', channel, [SHORT, NARROW, NORMAL], [SHORT, NARROW, NORMAL]],
	// Tall: the owner's card is in the picture
	['channel-owner-self', owner('self'), [TALL], []],
	['channel-owner-chosen', owner('chosen'), [TALL, NORMAL], []],
	['channel-owner-invited', owner('invited'), [TALL, NORMAL], []],
	['channel-owner-results', owner('results'), [TALL, NORMAL], []],
	['tags', importing('tags-long', { TOOLS_DEMO_IMPORT_ROW: '4' }), [SHORT, NARROW, NORMAL], [SHORT]],
	['update-notes', asked('notes'), [SHORT, NARROW, NORMAL], [SHORT, NARROW, NORMAL]],
	['log-history', importing('log-history'), [SHORT, NARROW, NORMAL], [SHORT]],
	// The file whose log names the caption versions it made, each with its long ID
	['log-captions', importing('log-history', { TOOLS_DEMO_IMPORT_FILTER: 'Finished', TOOLS_DEMO_IMPORT_ROW: '0' }), [SHORT, NARROW, NORMAL], [SHORT]],
	['confirm', asked('reject-all', 'ApprovalWorkflow'), ['900x200', NARROW, NORMAL], ['900x200']],
	['preset', asked('preset', 'ApprovalWorkflow'), ['900x360', NORMAL], ['900x360']],
	['notice', asked('notice'), ['900x360', NORMAL], ['900x360']],
	['language', asked('language'), ['900x240', NORMAL], ['900x240']],
	['quit', { TOOLS_DEMO_PAGE: 'import', TOOLS_SCREENSHOT_QUIT: '1' }, ['900x220', NORMAL], ['900x220']],
];
const PAGES = ['Dashboard', 'Import', 'SocialSources', 'WatchManagement', 'ApprovalWorkflow', 'Analytics', 'Widgets', 'ServiceStatus', 'Settings', 'FFmpegSettings']
	.map((page) => [`page-${page.toLowerCase()}`, { TOOLS_DEMO_PAGE: page, TOOLS_DEMO_SCANNER: '1', TOOLS_DEMO_ROLE: 'super_admin' }, [SHORT, NARROW], []]);
PAGES.push(['page-log', importing('log', { TOOLS_DEMO_IMPORT: 'tag-shortened', TOOLS_DEMO_IMPORT_ROW: '0' }), [NORMAL], []]);

const wait = (ms) => new Promise((done) => setTimeout(done, ms));
async function run(name, vars, size, lang, end) {
	const png = resolve(join(out, `${name}-${size}${end ? '-end' : ''}-${lang}.png`));
	const log = png.replace(/png$/, 'txt');
	rmSync(log, { force: true });
	const app = spawn(exe, [], {
		stdio: 'ignore',
		// TOOLS_DEMO_UPDATE=none: without it the app asks for updates after 30 s
		env: { ...process.env, ...vars, TOOLS_DEMO: '1', TOOLS_DEMO_UPDATE: 'none', TOOLS_DEMO_LANG: lang, TOOLS_DEMO_THEME: process.env.CHECK_THEME ?? 'dark', TOOLS_SCREENSHOT: png, TOOLS_SCREENSHOT_SIZE: size, TOOLS_SCREENSHOT_DELAY_MS: '4000', TOOLS_SCREENSHOT_CROP: '0', TOOLS_DEMO_SCROLL_LOG: log, TOOLS_DEMO_SCROLL: end ? 'end' : 'top' },
	});
	let ended = false;
	app.on('exit', () => (ended = true));
	for (let t = 0; t < 60_000 && !ended; t += 200) await wait(200);
	if (!ended) app.kill('SIGKILL');
	return existsSync(log) && existsSync(png) ? readFileSync(log, 'utf8').trim().split('\n') : ['FAIL\tno measurement or no picture'];
}

let failed = 0, bars = 0;
for (const [name, vars, sizes, scrolls] of [...DIALOGS, ...PAGES]) {
	if (filter && !name.includes(filter)) continue;
	const dialog = !name.startsWith('page-');
	for (const lang of ['en', 'ar']) {
		for (const size of sizes) {
			// Each dialog at its top and its end; a page is measured at both in one start
			for (const end of dialog && scrolls.includes(size) ? [false, true] : [false]) {
				const lines = await run(name, vars, size, lang, end);
				const problems = lines.filter((l) => l.startsWith('FAIL'));
				const found = lines.filter((l) => l.startsWith('bar')).length;
				if (dialog && !lines.some((l) => l.startsWith('shown\tdialog'))) problems.push('FAIL\tno dialog is open');
				if (scrolls.includes(size) && !found) problems.push('FAIL\tthere is no bar to measure');
				bars += found;
				failed += problems.length;
				console.log(`${problems.length ? 'FAIL' : 'ok  '} ${name} ${size}${end ? ' end' : ''} ${lang}: ${lines.join(' | ').replaceAll('\t', ' ')}`);
				for (const problem of problems) console.log(`::error::${name} ${size} ${lang}: ${problem.slice(5)}`);
			}
		}
	}
}
console.log(`${bars} bars measured, ${failed} problems`);
if (failed || !bars) process.exit(1);
