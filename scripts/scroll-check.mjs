#!/usr/bin/env node
/**
 * No scroll bar covers anything (the owner's report 2026-12-28: the New channel dialog's bar was drawn over the form), no text
 * is wider than its place (the same dialog cut the owner's email in the middle of a letter), and nothing lies over anything
 * else. Starts the app's demo mode with each dialog and page open, in a short, a narrow and a normal window, in English and
 * Arabic. The app measures itself (Shell/DemoScroll.cs) and renders a picture. Nothing is sent to any server.
 * Usage: scroll-check.mjs <exe> <pictures dir> [name filter], with CHECK_PART=2/4 only the second of four parts
 */
import { spawn } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync } from 'node:fs';
import { join, resolve } from 'node:path';

const [exe, out, filter] = process.argv.slice(2);
mkdirSync(out, { recursive: true });
const SHORT = '900x480', NARROW = '420x620', TALL = '420x900', NORMAL = '1280x800';
const importing = (dialog, more = {}) => ({ TOOLS_DEMO_PAGE: 'import', TOOLS_DEMO_IMPORT_DIALOG: dialog, ...more });
const queued = (dialog, more = {}) => ({ TOOLS_DEMO_PAGE: 'queue', TOOLS_DEMO_IMPORT_DIALOG: dialog, ...more });
const asked = (dialog, page = 'dashboard') => ({ TOOLS_DEMO_PAGE: page, TOOLS_DEMO_DIALOG: dialog });
const owner = (state) => importing('channel', { TOOLS_DEMO_IMPORT_CHANNEL: 'filled', TOOLS_DEMO_ROLE: 'super_admin', TOOLS_DEMO_IMPORT_OWNER: state });
const folders = (state, more = {}) => ({ TOOLS_DEMO_PAGE: 'ChannelFolders', TOOLS_DEMO_FOLDERS: state, ...more });
const channel = importing('channel', { TOOLS_DEMO_IMPORT_CHANNEL: 'filled', TOOLS_DEMO_ROLE: 'super_admin' });

/** name, what the app opens, the windows it opens in; `scrolls`: the windows where there must be a bar. */
const DIALOGS = [
	['new-channel', channel, [SHORT, NARROW, NORMAL], [SHORT, NARROW, NORMAL]],
	// Tall: the owner's card is in the picture
	['channel-owner-self', owner('self'), [TALL], []],
	['channel-owner-chosen', owner('chosen'), [TALL, NORMAL], []],
	['channel-owner-invited', owner('invited'), [TALL, NORMAL], []],
	['channel-owner-results', owner('results'), [TALL, NORMAL], []],
	['tags', queued('tags-long', { TOOLS_DEMO_IMPORT_ROW: '4' }), [SHORT, NARROW, NORMAL], [SHORT]],
	['update-notes', asked('notes'), [SHORT, NARROW, NORMAL], [SHORT, NARROW, NORMAL]],
	['log-history', queued('log-history'), [SHORT, NARROW, NORMAL], [SHORT]],
	// The file whose log names the caption versions it made, each with its long ID
	['log-captions', queued('log-history', { TOOLS_DEMO_IMPORT_FILTER: 'Finished', TOOLS_DEMO_IMPORT_ROW: '0' }), [SHORT, NARROW, NORMAL], [SHORT]],
	['folder-add', folders('list', { TOOLS_DEMO_FOLDERS_OPEN: 'add-filled' }), [SHORT, NARROW, NORMAL], [SHORT, NARROW]],
	['folder-taken', folders('list', { TOOLS_DEMO_FOLDERS_OPEN: 'add-overlap' }), [NARROW, NORMAL], []],
	['folder-edit', folders('list', { TOOLS_DEMO_FOLDERS_OPEN: 'edit' }), [NARROW, NORMAL], []],
	['folder-remove', folders('list', { TOOLS_DEMO_FOLDERS_OPEN: 'remove' }), ['900x300', NARROW, NORMAL], ['900x300']],
	['notice', asked('notice'), ['900x360', NORMAL], ['900x360']],
	['language', asked('language'), ['900x240', NORMAL], ['900x240']],
	['quit', { TOOLS_DEMO_PAGE: 'import', TOOLS_SCREENSHOT_QUIT: '1' }, ['900x220', NORMAL], ['900x220']],
];
const PAGES = ['Dashboard', 'Import', 'Queue', 'ChannelFolders', 'SocialSources', 'Widgets', 'Settings', 'FFmpegSettings']
	.map((page) => [`page-${page.toLowerCase()}`, { TOOLS_DEMO_PAGE: page, TOOLS_DEMO_ROLE: 'super_admin' }, [SHORT, NARROW, NORMAL], []]);
const page = (name, page, more, sizes = [NARROW]) => PAGES.push([`page-${name}`, { TOOLS_DEMO_PAGE: page, TOOLS_DEMO_ROLE: 'super_admin', ...more }, sizes, []]);
// A page's other states, and names as long as real ones can be
page('dashboard-long', 'Dashboard', { TOOLS_DEMO_LONG: '1' }, [NARROW, SHORT, NORMAL]);
for (const state of ['empty', 'first', 'result', 'settled', 'decide', 'failed', 'away', 'stopped', 'many', 'before']) page(`channelfolders-${state}`, 'ChannelFolders', { TOOLS_DEMO_FOLDERS: state }, [NARROW, NORMAL]);
for (const state of ['asks', 'asks-none', 'asks-caption', 'asks-limit']) page(`channelfolders-${state}`, 'ChannelFolders', { TOOLS_DEMO_FOLDERS: state, TOOLS_DEMO_FOLDERS_OPEN: 'asks' }, [NARROW, NORMAL]);
page('channelfolders-titles', 'ChannelFolders', { TOOLS_DEMO_FOLDERS: 'asks-done', TOOLS_DEMO_FOLDERS_OPEN: 'titles' }, [NARROW, NORMAL]);
page('channelfolders-files', 'ChannelFolders', { TOOLS_DEMO_FOLDERS: 'decide', TOOLS_DEMO_FOLDERS_OPEN: 'files' }, [NARROW, NORMAL]);
for (const state of ['empty', 'stopped']) page(`dashboard-${state}`, 'Dashboard', { TOOLS_DEMO_FOLDERS: state }, [NARROW, NORMAL]);
page('queue-folder', 'Queue', { TOOLS_DEMO_FOLDERS: 'list', TOOLS_DEMO_IMPORT_FROM: 'folder' }, [NARROW, NORMAL]);
for (const state of ['job', 'items', 'takeout', 'add']) page(`socialsources-${state}`, 'SocialSources', { TOOLS_DEMO_SOCIAL: state }, [NARROW, NORMAL]);
page('import-empty', 'import', { TOOLS_DEMO_IMPORT: 'empty' });
page('queue-empty', 'queue', { TOOLS_DEMO_IMPORT: 'empty' });
page('queue-channels', 'queue', { TOOLS_DEMO_QUEUE: 'channels' }, [NARROW, NORMAL]);
page('queue-empty-paused', 'queue', { TOOLS_DEMO_QUEUE: 'paused-empty' });
PAGES.push(['page-log', queued('log', { TOOLS_DEMO_IMPORT: 'tag-shortened', TOOLS_DEMO_IMPORT_ROW: '0' }), [NORMAL], []]);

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

const [part, parts] = (process.env.CHECK_PART ?? '1/1').split('/').map(Number);
let failed = 0, bars = 0;
for (const [at, [name, vars, sizes, scrolls]] of [...DIALOGS, ...PAGES].entries()) {
	if (at % parts !== part - 1) continue;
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
