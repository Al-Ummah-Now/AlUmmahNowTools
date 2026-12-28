#!/usr/bin/env node
/**
 * The boxes that suggest while one types, in the real app with the system's own keyboard (the owner's report 2026-11-25: the
 * channels found in Import showed and vanished at once). Starts the app's demo mode on a page, types, and fails unless the
 * list stays. Usage: suggest-check.mjs <exe> <page> [pictures dir]; the page NewChannel is the owner box of Import's New channel dialog.
 * The page ImportBars is another check with the same keyboard: the way through the bars under Import's long list, and their More menu.
 * ImportTitles is a third one: the link that uses all suggested titles goes once pressed, and the keyboard goes on beside it.
 * ApprovalsLoading is a fourth one: what is typed into the Approvals page before the scanner has answered takes nothing of its list away (#207).
 * The keyboard: SendKeys on Windows, System Events on macOS, xdotool on Linux (run under xvfb-run).
 */
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const [exe, page, pictures] = process.argv.slice(2);
const log = join(mkdtempSync(join(tmpdir(), 'suggest-')), 'log.tsv');
const dialog = page === 'NewChannel';
const titles = page === 'ImportTitles';
const loading = page === 'ApprovalsLoading';
const bars = page === 'ImportBars' || titles;
const server = page === 'Import' || page === 'SocialSources'; // the list comes from the server, with its rows about the search
const env = {
	...process.env,
	TOOLS_DEMO: '1', TOOLS_DEMO_LANG: process.env.CHECK_LANG ?? 'en', TOOLS_DEMO_THEME: process.env.CHECK_THEME ?? 'dark', TOOLS_DEMO_UPDATE: 'none',
	TOOLS_DEMO_PAGE: dialog ? 'Import' : page, ...(dialog && { TOOLS_DEMO_IMPORT_DIALOG: 'channel', TOOLS_DEMO_IMPORT_CHANNEL: 'filled' }), TOOLS_DEMO_ROLE: 'super_admin', TOOLS_DEMO_IMPORT: 'empty', TOOLS_DEMO_SOCIAL: 'all', TOOLS_DEMO_SCANNER: '1',
	TOOLS_DEMO_CHANNELS_MS: '1500', TOOLS_DEMO_SUGGEST_LOG: log,
	...(loading && { TOOLS_DEMO_PAGE: 'ApprovalWorkflow', TOOLS_DEMO_APPROVALS: 'held' }),
	...(bars && { TOOLS_DEMO_PAGE: 'Import', TOOLS_DEMO_IMPORT: titles ? 'title-suggestions' : 'review-long', TOOLS_DEMO_IMPORT_LIST: 'top', TOOLS_DEMO_SUGGEST_LOG: '', TOOLS_DEMO_FOCUS_LOG: log, TOOLS_DEMO_FOCUS_SIZE: '480x640' }),
};
const app = spawn(exe, [], { env, stdio: 'ignore' });
let ended = false;
app.on('exit', () => (ended = true));
const wait = (ms) => new Promise((done) => setTimeout(done, ms));

const lines = () => (existsSync(log) ? readFileSync(log, 'utf8').trim().split('\n').filter(Boolean) : []);
const state = () => {
	const [ms, open, items, focus, text, first, row, under, chosen, shown, said, files] = (lines().at(-1) ?? '').split('\t');
	const of = (field) => (field ?? '').split('=').slice(1).join('=');
	return { ms: Number(ms), open: of(open) === '1', items: Number(of(items) || 0), focus: of(focus), text: of(text), first: of(first), row: of(row), under: of(under), chosen: of(chosen), dialog: of(shown) === '1', said: of(said), files: of(files) };
};

function run(command, args, timeout = 30_000) {
	const r = spawnSync(command, args, { encoding: 'utf8', timeout });
	if (r.status !== 0) throw new Error(`${command} ${args.join(' ')}: ${r.error ?? ''} ${r.stderr} ${r.stdout}`);
	return r.stdout;
}

const powershell = (script) => run('powershell', ['-NoProfile', '-STA', '-Command', script]);
/** Windows opens each window lower than the one before, down to where a row lies behind the taskbar. */
const moved = (to) => powershell(`Add-Type -Name S -Namespace W -MemberDefinition '[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] public struct R { public int L; public int T; public int Right; public int B; } [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool GetWindowRect(System.IntPtr h, out R r); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool MoveWindow(System.IntPtr h, int x, int y, int w, int t, bool p);'; $h = (Get-Process -Id ${app.pid}).MainWindowHandle; $r = New-Object W.S+R; [W.S]::GetWindowRect($h, [ref]$r) | Out-Null; [W.S]::MoveWindow($h, ${to}, $true) | Out-Null`);
/** System Events sends keys to the current key window. Check it in the same call as each input. */
function macKeyWindow(commands = []) {
	const script = [
		'tell application "System Events"',
		`set targetApp to first application process whose unix id is ${app.pid}`,
		'repeat 20 times',
		'if not (frontmost of targetApp) then set frontmost of targetApp to true',
		'if frontmost of targetApp and (exists window 1 of targetApp) then',
		'if value of attribute "AXFocusedWindow" of targetApp is not missing value then',
		...commands,
		'return true',
		'end if',
		'perform action "AXRaise" of window 1 of targetApp',
		'end if',
		'delay 0.1',
		'end repeat',
		'end tell',
		'return false',
	];
	return run('osascript', script.flatMap((line) => ['-e', line])).trim() === 'true';
}
function macInput(commands) {
	if (!macKeyWindow(commands)) throw new Error(`macOS has no focused window for ${page} (PID ${app.pid})`);
}

const KEYS = {
	win32: { front: () => powershell(`(New-Object -ComObject WScript.Shell).AppActivate(${app.pid})`).includes('True'), text: (t) => powershell(`Add-Type -AssemblyName System.Windows.Forms; foreach ($c in '${t}'.ToCharArray()) { [System.Windows.Forms.SendKeys]::SendWait([string]$c); Start-Sleep -Milliseconds 150 }`), top: () => moved('0, 0, $r.Right - $r.L, $r.B - $r.T'), narrower: () => moved('$r.L, $r.T, $r.Right - $r.L - 120, $r.B - $r.T'), click: (x, y) => powershell(`Add-Type -Name M -Namespace W -MemberDefinition '[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] public struct P { public int X; public int Y; } [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool ClientToScreen(System.IntPtr h, ref P p); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, System.UIntPtr e);'; $p = New-Object W.M+P; $p.X = ${x}; $p.Y = ${y}; [W.M]::ClientToScreen((Get-Process -Id ${app.pid}).MainWindowHandle, [ref]$p) | Out-Null; [W.M]::SetCursorPos($p.X, $p.Y) | Out-Null; Start-Sleep -Milliseconds 300; [W.M]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 80; [W.M]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)`), key: (k) => powershell(`Add-Type -AssemblyName System.Windows.Forms; [System.Windows.Forms.SendKeys]::SendWait('${{ Backspace: '{BACKSPACE}', Escape: '{ESC}', Down: '{DOWN}', Enter: '{ENTER}', Tab: '{TAB}', All: '^a' }[k]}')`) },
	darwin: {
		front: () => macKeyWindow(),
		text: (t) => macInput([...t].flatMap((c) => [`keystroke "${c}"`, 'delay 0.15'])),
		narrower: () => run('osascript', ['-e', `tell application "System Events" to tell (first process whose unix id is ${app.pid})`, '-e', 'set s to size of window 1', '-e', 'set size of window 1 to {(item 1 of s) - 120, item 2 of s}', '-e', 'end tell']),
		key: (k) => macInput([k === 'All' ? 'keystroke "a" using command down' : `key code ${{ Backspace: 51, Escape: 53, Down: 125, Enter: 36, Tab: 48 }[k]}`]),
	},
	linux: { front: () => true, text: (t) => run('xdotool', ['type', '--delay', '150', t]), key: (k) => run('xdotool', ['key', { Backspace: 'BackSpace', Escape: 'Escape', Down: 'Down', Enter: 'Return', Tab: 'Tab', All: 'ctrl+a' }[k]]) },
}[process.platform];

/** Keys go to the app in front, which another may stay for a while (the Finder, after a window before it went). */
async function front() {
	for (let i = 0; i < 20; i++) {
		if (KEYS.front()) return;
		await wait(1000);
	}
	throw new Error('the app could not be put in front');
}

const problems = [];
function expect(what, ok) {
	const s = state();
	// Wherever it opens, the channel lists lie under their box (they are placed anew at every change)
	const placed = !s.open || (s.under !== '' && Math.abs(Number(s.under)) <= 2);
	console.log(`${ok(s) && placed ? 'ok  ' : 'FAIL'} ${page}: ${what} -- ${JSON.stringify(s)}`);
	if (!ok(s)) problems.push(what);
	if (!placed) problems.push(`${what}: the list is not under its box (${s.under})`);
}
/** Everything the list did from `ms` on. */
const since = (ms) => lines().filter((l) => Number(l.split('\t')[0]) > ms);

function picture(name) {
	if (!pictures) return;
	mkdirSync(pictures, { recursive: true });
	const file = join(pictures, `${page}-${name}.png`);
	try {
		if (process.platform === 'win32') powershell(`Add-Type -AssemblyName System.Windows.Forms,System.Drawing; $b=[System.Windows.Forms.Screen]::PrimaryScreen.Bounds; $i=New-Object System.Drawing.Bitmap $b.Width,$b.Height; [System.Drawing.Graphics]::FromImage($i).CopyFromScreen($b.Location,[System.Drawing.Point]::Empty,$b.Size); $i.Save('${file}')`);
		else if (process.platform === 'darwin') run('screencapture', ['-x', file]);
		else run('import', ['-window', 'root', file]);
	} catch (e) { console.log(`no picture ${name}: ${e.message}`); }
}

const SEERAH = 'ch_demo_seerah';
/** The row the arrow key was on, as the box said it: what is typed after it is added to it. */
const ALL_FIRST = () => state().first;
/** The keyboard goes back to the box (a file the app looks for: Tab alone goes where the page's order says). */
async function back() {
	const request = `${log}.focus`;
	writeFileSync(request, '');
	for (let i = 0; i < 100 && !ended; i++) {
		if (!existsSync(request) && state().focus === 'TextBox') return;
		await wait(50);
	}
	throw new Error(`the app did not focus the suggestion textbox: ${JSON.stringify(state())}`);
}
const [SOME, NONE] = ['se', 'zz'];
/** Enter and Escape in the owner box are its list's: neither makes the channel nor closes the dialog with it. */
async function ownerBox() {
	expect('moving to the empty box offers the admin', (s) => s.dialog && s.open && s.items === 1);
	// Whole at once: the app looks for it all the time
	writeFileSync(`${log}.name`, 'sal');
	renameSync(`${log}.name`, `${log}.create`);
	await wait(2500);
	expect('a name typed and Create pressed at once: no channel is made, and the field says why', (s) => s.dialog && s.text === 'sal' && !s.chosen && s.said !== '');
	await back();
	KEYS.key('All');
	KEYS.text('sal');
	await wait(3500);
	picture('found');
	expect('what is typed is found, and the list stays', (s) => s.dialog && s.open && s.items === 2 && s.text === 'sal');
	KEYS.key('Escape');
	await wait(1500);
	expect('Escape closes the list, not the dialog', (s) => s.dialog && !s.open && s.text === 'sal' && !s.chosen);
	KEYS.key('Backspace');
	await wait(3500);
	expect('typing opens it again', (s) => s.dialog && s.open && s.items === 2);
	KEYS.key('Down');
	await wait(700);
	expect('the arrow key chooses nothing', (s) => s.dialog && s.open && !s.chosen);
	KEYS.key('Enter');
	await wait(2000);
	picture('chosen');
	expect('Enter chooses the person and makes no channel', (s) => s.dialog && !s.open && s.chosen === 'usr_0000000000000000000000000000a001');
	KEYS.key('Enter');
	await wait(2000);
	expect('Enter once more makes no channel either', (s) => s.dialog && s.chosen === 'usr_0000000000000000000000000000a001');
	KEYS.key('Escape');
	await wait(2000);
	expect('Escape without a list closes the dialog', (s) => !s.dialog);
}
async function listChecks() {
	if (server) expect('moving to the empty box lists the first channels, and they stay', (s) => s.open && s.items > 1);
	KEYS.text(SOME);
	await wait(400);
	const typedAt = state().ms;
	await wait(3000);
	picture('found');
	expect('what is typed is found, and the list stays', (s) => s.open && s.items > 0 && s.text === SOME);
	console.log(since(typedAt).join('\n'));
	if (server) {
		KEYS.text(NONE);
		await wait(250);
		picture('searching');
		await wait(3000);
		picture('none');
		expect('nothing found: the list says so', (s) => s.open && s.items === 1 && s.text === SOME + NONE);
		for (const _ of NONE) KEYS.key('Backspace');
		await wait(3000);
		expect('found again after Backspace', (s) => s.open && s.items > 0 && s.text === SOME);
	}
	KEYS.key('Escape');
	await wait(2000);
	expect('Escape closes the list, and it stays closed', (s) => !s.open && s.focus === 'TextBox');
	if (server) {
		KEYS.key('Backspace');
		await wait(100);
		KEYS.key('Escape');
		await wait(2500);
		expect('Escape before the search has answered: the answer does not open it again', (s) => !s.open);
		KEYS.text('e');
	} else {
		KEYS.key('Backspace');
	}
	await wait(3000);
	expect('typing opens it again', (s) => s.open && s.items > 0);
	KEYS.key('Down');
	await wait(700);
	expect('the arrow key moves into the list, which stays open, and chooses nothing', (s) => s.open && s.text.length > 2 && !s.chosen);
	picture('arrow');
	KEYS.key('Enter');
	await wait(2500);
	// On Approvals the box is a filter: what is chosen lists fewer than the 5 waiting
	expect('Enter chooses and closes, and it stays closed', (s) => !s.open && s.text.length > 2 && (!server || s.chosen === SEERAH) && (page !== 'ApprovalWorkflow' || (s.files !== '' && s.files !== '22/5')));
	picture('chosen');
	if (KEYS.click) {
		KEYS.key('All');
		KEYS.text(SOME);
		await wait(3000);
		expect('typing over the chosen one opens it again', (s) => s.open && s.items > 0 && s.text === SOME && s.row !== '');
		const [x, y] = state().row.split(',');
		KEYS.click(x, y);
		await wait(2500);
		expect('a click chooses and closes, and it stays closed', (s) => !s.open && s.text.length > SOME.length && (!server || s.chosen === SEERAH));
		picture('clicked');
		await front();
	}
	if (server) {
		// Every channel has an "a" and an "r"; the one chosen is Seerah's
		const again = async (what, letter) => {
			await back();
			KEYS.key('All');
			KEYS.text(letter);
			await wait(1000);
			expect(`${what}: the list is open while the server is asked`, (s) => s.open && s.text === letter);
			await wait(2500);
			expect(`${what}: several are found`, (s) => s.open && s.items === 3 && s.text === letter);
		};
		await again('arrow then Escape', 'a');
		KEYS.key('Down');
		await wait(500);
		expect('the arrow key is on another channel, which is not chosen', (s) => s.open && s.text !== 'a' && s.chosen === SEERAH);
		KEYS.key('Escape');
		await wait(1500);
		expect('arrow then Escape keeps what was typed and what was chosen', (s) => !s.open && s.text === 'a' && s.chosen === SEERAH);
		await again('arrow then Tab', 'r');
		KEYS.key('Down');
		await wait(500);
		KEYS.key('Tab');
		await wait(1500);
		expect('arrow then Tab keeps what was typed and what was chosen', (s) => !s.open && s.focus !== 'TextBox' && s.text === 'r' && s.chosen === SEERAH);
		await back();
		KEYS.key('All');
		KEYS.text('zz');
		KEYS.key('Tab');
		await wait(2500);
		expect('Tab before the search has answered: it is given up, the rows are as before', (s) => !s.open && s.focus !== 'TextBox' && s.items === 3 && s.text === 'zz');
		await back();
		KEYS.key('All');
		KEYS.text('se');
		KEYS.key('Enter');
		await wait(2500);
		expect('Enter before the search has answered: it is given up, and nothing is chosen', (s) => !s.open && s.focus === 'TextBox' && s.text === 'se' && s.chosen === SEERAH);
		// The arrow keys were on a row, then something else is typed: Enter does not take that row
		await again('arrow, typing, Enter', 'a');
		KEYS.key('Down');
		await wait(300);
		KEYS.text('h');
		KEYS.key('Enter');
		await wait(2500);
		expect('arrow, typing, Enter: the row the arrow was on is not chosen', (s) => !s.open && s.text === `${ALL_FIRST()}h` && s.chosen === SEERAH);
	}
	// The list closes with the box's width, on every page, and opens under the box again
	const [WORD, OTHER] = ['se', 'h'];
	await back();
	KEYS.key('All');
	KEYS.text(WORD);
	await wait(3000);
	expect('before the window gets narrower: the list is open', (s) => s.open && s.items > 0);
	if (KEYS.narrower) {
		KEYS.narrower();
		await wait(1500);
		expect('the window got narrower: the list is closed', (s) => !s.open && s.text === WORD);
	}
	await front();
	await back();
	KEYS.key('All');
	KEYS.text(server ? OTHER : 'e');
	await wait(3000);
	expect('typing opens it under the box again', (s) => s.open && s.items > 0);
	if (!server) {
		const refresh = async () => {
			writeFileSync(`${log}.refresh`, '');
			await wait(2000);
		};
		await refresh();
		expect('the names are loaded again while the list is open: it stays', (s) => s.open && s.items > 0 && s.text === 'e');
		KEYS.key('Escape');
		await wait(800);
		await refresh();
		expect('the names are loaded again after Escape: it stays closed', (s) => !s.open && s.text === 'e');
		KEYS.key('All');
		KEYS.text(WORD);
		await wait(1500);
		expect('typing opens it again after that', (s) => s.open && s.items > 0 && s.text === WORD);
	}
}
/** The demo scanner holds its answer until `.answer` is there: 22 videos, 5 of them waiting, one of these in Friday Khutbah. */
async function loadingChecks() {
	expect('the scanner has not answered: nothing is listed', (s) => s.files === '' && s.focus === 'TextBox');
	KEYS.text('fri');
	await wait(1000);
	picture('typing');
	expect('typed while it loads', (s) => s.files === '' && s.text === 'fri');
	writeFileSync(`${log}.answer`, '');
	for (let i = 0; i < 200 && !ended && !state().files; i++) await wait(50);
	expect('the scanner answers: the list is there, and so is what was typed', (s) => s.files === '22/5' && s.text === 'fri' && s.focus === 'TextBox');
	KEYS.text('d');
	await wait(3000);
	picture('found');
	expect('typing on finds the channel', (s) => s.open && s.items === 1 && s.text === 'frid' && s.files === '22/5');
	KEYS.key('Enter');
	await wait(2000);
	picture('chosen');
	expect('Enter lists the channel alone', (s) => !s.open && s.text === 'Friday Khutbah' && s.files === '22/1');
}
/** What the keyboard is on, by the control's name (a menu's row: by its words). */
const focus = () => (lines().at(-1) ?? '').split('\t').find((field) => field.startsWith('focus='))?.slice(6) ?? '';
async function until(what, wanted, ms = 6000) {
	for (let t = 0; t < ms && ![wanted].flat().includes(focus()); t += 50) await wait(50);
	const ok = [wanted].flat().includes(focus());
	console.log(`${ok ? 'ok  ' : 'FAIL'} ${page}: ${what} -- on ${focus()}, expected ${[wanted].flat().join(' or ')}`);
	if (!ok) problems.push(`${what}: on "${focus()}", expected "${[wanted].flat().join(' or ')}"`);
	return ok;
}
async function startAt(name) {
	writeFileSync(`${log}.name`, name);
	renameSync(`${log}.name`, `${log}.focus`);
	// Taken by the app first: where the keyboard was there already, a key sent before that would be undone by it
	for (let t = 0; t < 6000 && existsSync(`${log}.focus`); t += 50) await wait(50);
	await until(`the keyboard starts at ${name}`, name);
}
/** Tab after Tab, the controls in this order. */
async function tabs(from, ...order) {
	await startAt(from);
	for (const next of order) {
		KEYS.key('Tab');
		await until(`Tab from ${from} goes to ${next}`, next);
		from = next;
	}
}
async function titleChecks() {
	await startAt('AcceptTitlesLink');
	KEYS.key('Enter');
	await until('all suggested titles are used: the keyboard goes on from the start of the row of links', 'SelectAllLink');
	// It stays there, and was never on a video's tick on the way
	await wait(1000);
	await until('it stays there', 'SelectAllLink');
	const ticks = lines().slice(1).filter((l) => l.includes('focus=CheckBox'));
	if (ticks.length) problems.push(`the keyboard was on a video's tick: ${ticks.join(' | ')}`);
	picture('used');
}
async function barChecks() {
	let menu = env.TOOLS_DEMO_LANG === 'ar' ? ['إيقاف الرفع الجديد مؤقتًا', 'إعادة فحص الكل', 'إزالة ما اكتمل', 'تحديد الكل'] : ['Pause new uploads', 'Recheck all', 'Clear finished', 'Select all'];
	/** Opens the menu with the keyboard and goes down to its last row. */
	const through = async () => {
		KEYS.key('Enter');
		await wait(1000);
		if (!menu.includes(focus())) KEYS.key('Down');
		await until('the menu opens on its first row', menu[0]);
		for (const row of menu.slice(1)) {
			KEYS.key('Down');
			await until(`the arrow key goes to ${row}`, row);
		}
	};
	await tabs('NeedsYouLink', 'GoToQueueLink', 'AddButton');
	picture('review');
	await startAt('GoToQueueLink');
	KEYS.key('Enter');
	await until('Go to the queue: the keyboard is in the bar of the queue', 'QueueMoreButton');
	picture('queue');
	await tabs('NeedsYouButton', 'RetryAllFailedButton', 'PauseAllButton', 'ResumeAllButton');
	// How many of the others fit depends on the system's font and the language: the menu has the rest, in the same order
	const extras = ['PauseNewButton', 'RecheckAllButton', 'ClearFinishedButton'];
	for (let shown = 0; shown <= extras.length; shown++) {
		const before = focus();
		KEYS.key('Tab');
		for (let t = 0; t < 3000 && focus() === before; t += 50) await wait(50);
		await wait(200);
		if (focus() !== extras[shown]) {
			menu = menu.slice(shown);
			break;
		}
	}
	await until('Tab goes on to the menu with what does not fit', 'QueueMoreButton');
	await through();
	picture('more');
	KEYS.key('Escape');
	await until('Escape closes the menu, back on its button', 'QueueMoreButton');
	await through();
	KEYS.key('Enter');
	await until('Select all: the keyboard is in the bar of the rows ticked', 'ClearQueueSelectionButton');
	picture('ticked');
	await tabs('ClearQueueSelectionButton', 'RetrySelectedButton', 'RemoveSelectedButton');
	KEYS.key('Escape');
	await until('Escape unticks the rows: the keyboard is back in the bar of the queue', 'QueueMoreButton');
	// Its button goes once all are paused
	await startAt('PauseAllButton');
	KEYS.key('Enter');
	await wait(2500);
	const inBar = ['NeedsYouButton', 'RetryAllFailedButton', 'PauseAllButton', 'ResumeAllButton', 'ResumeNewButton', ...extras, 'SelectQueueButton', 'QueueMoreButton'].includes(focus());
	console.log(`${inBar ? 'ok  ' : 'FAIL'} ${page}: Pause all: the keyboard stays in the bar -- on ${focus()}`);
	if (!inBar) problems.push(`Pause all: the keyboard left the bar, on "${focus()}"`);
	picture('paused');
	// The filter above the rows: one stop, and the arrow keys choose
	await startAt('FilterAll');
	for (const next of ['FilterNeedsYou', 'FilterInProgress', 'FilterFinished']) {
		KEYS.key('Down');
		await until(`the arrow key chooses ${next}`, next);
	}
	picture('filter');
	KEYS.key('Down');
	await until('the arrow key goes round to FilterAll', 'FilterAll');
	// The count in the bar: one press lists what stopped alone, one more lists all again
	await startAt('NeedsYouButton');
	KEYS.key('Enter');
	await wait(1500);
	await until('Needs you: the keyboard stays on its button', 'NeedsYouButton');
	picture('stopped');
	KEYS.key('Enter');
	await wait(1500);
	await until('Show all: the keyboard stays on its button', 'NeedsYouButton');
	// The same count while the videos to add are on screen
	await startAt('SelectAllLink');
	await wait(1500);
	await startAt('NeedsYouLink');
	KEYS.key('Enter');
	// The last button of the bar: the menu, or Select all where the system's font lets every button fit
	await until('Needs you, from the videos to add: the keyboard is in the bar of the queue', ['QueueMoreButton', 'SelectQueueButton']);
	picture('stopped-link');
}
try {
	for (let i = 0; i < 240 && !ended && !lines().length; i++) await wait(500);
	if (!lines().length) throw new Error(ended ? 'the app ended' : 'the box was not found');
	KEYS.top?.();
	await front();
	if (bars) {
		// The page has its size and its place in the list by then
		await wait(6000);
		await (titles ? titleChecks() : barChecks());
	} else {
		await back();
		await wait(3000);
		await (dialog ? ownerBox() : loading ? loadingChecks() : listChecks());
	}
} catch (e) {
	problems.push(e.message);
	console.log(e.stack);
	picture('error');
} finally {
	console.log(`--- ${page}: everything the list did\n${lines().join('\n')}`);
	app.kill(process.platform === 'win32' ? undefined : 'SIGKILL');
}
if (problems.length) {
	for (const p of problems) console.log(`::error::suggestions on ${page}: ${p}`);
	process.exit(1);
}
console.log(`suggestions on ${page}: passed`);
process.exit(0);
