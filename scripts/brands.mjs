#!/usr/bin/env node
/**
 * The platform's brands (wiki AUN-TENANTS 3.5). One app serves them all: brands/brands.json is the checked copy of AlUmmahNow's
 * packages/tenancy/brands.json at the commit in brands/SOURCE, and brands/<id>/tools.json has this app's sign-in clients there.
 *
 *   brands.mjs check         the copy is the recorded one, and every brand's clients are complete
 *   brands.mjs stale         the copy is the one on AlUmmahNow's main
 *   brands.mjs sync <commit> takes the copy from that commit
 */
import { createHash } from 'node:crypto';
import { existsSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', 'brands');
const PATH = 'packages/tenancy/brands.json';
const VERSION = 1; // of brands.json's shape (ToolsBrands.Version)
const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/;

const fail = (message) => { throw new Error(message); };
const text = (...p) => readFileSync(join(ROOT, ...p), 'utf8').replace(/\r\n/g, '\n');
const sha256 = (value) => createHash('sha256').update(value).digest('hex');
const at = (ref) => fetch(`https://raw.githubusercontent.com/Al-Ummah-Now/AlUmmahNow/${ref}/${PATH}`);
const shape = (value) => JSON.parse(value).version === VERSION ? value : fail(`brands.json has another shape than ${VERSION}, the one this app reads`);

function check() {
	const copy = shape(text('brands.json'));
	if (text('SOURCE').trim().split(' ').at(-1) !== sha256(copy)) fail('brands/brands.json is not the copy brands/SOURCE records. Do not edit it: run scripts/brands.mjs sync <commit>');
	const { brands } = JSON.parse(copy);
	for (const { id, environments } of brands) {
		// Without a file the brand is not offered; with one, every environment the app can reach has its client
		if (!existsSync(join(ROOT, id, 'tools.json'))) {
			if (id === 'default') fail('brands/default/tools.json is missing');
			console.log(`::notice::${id} has no brands/${id}/tools.json: Tools does not offer it`);
			continue;
		}
		const { clients } = JSON.parse(text(id, 'tools.json'));
		for (const [name, { hosts }] of Object.entries(environments))
			if (hosts.auth && hosts.adminApi && hosts.api && !UUID.test(clients[name] ?? '')) fail(`brands/${id}/tools.json has no ${name} client`);
	}
	for (const folder of readdirSync(ROOT, { withFileTypes: true }).filter((e) => e.isDirectory()))
		if (!brands.some((b) => b.id === folder.name)) fail(`brands/${folder.name} is of no brand in brands.json`);
	console.log(`brands.json: ${brands.map((b) => b.id).join(', ')}`);
}

async function stale() {
	const response = await at('main');
	if (response.status === 404) return console.log('::notice::AlUmmahNow main has no packages/tenancy/brands.json yet: nothing to compare');
	if (!response.ok) fail(`could not read AlUmmahNow's brands.json: ${response.status}`);
	if ((await response.text()) !== text('brands.json')) fail('brands/brands.json is out of date. Run scripts/brands.mjs sync <commit on main> and commit');
	console.log('brands.json is the one on main');
}

async function sync(commit) {
	if (!/^[0-9a-f]{40}$/.test(commit ?? '')) fail('usage: brands.mjs sync <full commit of AlUmmahNow>');
	const response = await at(commit);
	if (!response.ok) fail(`could not read brands.json at ${commit}: ${response.status}`);
	const copy = shape(await response.text());
	writeFileSync(join(ROOT, 'brands.json'), copy);
	writeFileSync(join(ROOT, 'SOURCE'), `Al-Ummah-Now/AlUmmahNow ${commit} ${PATH} sha256 ${sha256(copy)}\n`);
	check();
}

const [command, commit] = process.argv.slice(2);
const run = { check, stale, sync }[command] ?? (() => fail('usage: brands.mjs check | stale | sync <commit>'));
Promise.resolve().then(() => run(commit)).catch((e) => { console.error(`::error::${e.message}`); process.exit(1); });
