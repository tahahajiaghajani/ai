// Build machine: Raval's third-party notices, written from what the installer really ships (Node.js 18 or later,
// built-ins only; build-installer.ps1 runs it, the Packaging tests check it):
//
//   node third-party-notices.mjs server --assets <server\src\Raval.Server\obj\project.assets.json> --out <licenses> [--runtime]
//     The NuGet packages compiled into raval.exe (the assets file after `dotnet publish -r win-x64`): server-packages.txt
//     with each package's version, licence, copyright line, licence text and the notices it carries, and the files of
//     others built into raval.exe as resources (notices.json 'embedded': the fonts of its PDF files); with --runtime
//     also the licence and third-party notices of the .NET runtime packs inside the self-contained raval.exe (dotnet\).
//   node third-party-notices.mjs web --lock <web\package-lock.json> --out <licenses>
//     The npm packages of the web app (production dependencies of the lockfile) with the licence and NOTICE files they
//     ship in node_modules (npm ci first), and the data files of others the web app bundles (notices.json 'data': the
//     map of Iran in public\maps): web-packages.txt.
//   --check resolves everything and writes nothing; --product NAME names the product in the headings.
//
// A licence's text comes from the package's own licence file or from the bundled <SPDX id>.txt of packaging\licenses,
// printed under the package's copyright line (its metadata, or packaging\licenses\notices.json). A package without a
// licence text, or without the copyright line its licence asks to keep, is an error: every problem is listed and the
// exit code is 1 (the build fails), until the text or the line is added there.

import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';

const dataDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', 'licenses');
const RULE = '='.repeat(100);
// licences whose text asks to keep "the above copyright notice" with every copy
const NEEDS_COPYRIGHT = new Set(['MIT', 'BSD-2-Clause', 'BSD-3-Clause', 'ISC', 'PostgreSQL', 'Zlib', 'X11']);
// long texts printed once at the end of the file, referred to by the packages
const SHARED = new Set(['Apache-2.0']);

function parseArgs(argv) {
    const [mode, ...rest] = argv;
    const opts = { mode, check: false, runtime: false, product: 'Raval' };
    for (let i = 0; i < rest.length; i++) {
        const a = rest[i];
        if (a === '--check') opts.check = true;
        else if (a === '--runtime') opts.runtime = true;
        else if (['--assets', '--lock', '--out', '--target', '--product'].includes(a) && i + 1 < rest.length) opts[a.slice(2)] = rest[++i];
        else throw new Error(`unknown or incomplete argument '${a}'`);
    }
    if (mode !== 'server' && mode !== 'web') throw new Error('the first argument is server or web');
    if (mode === 'server' && !opts.assets) throw new Error('server needs --assets <project.assets.json>');
    if (mode === 'web' && !opts.lock) throw new Error('web needs --lock <package-lock.json>');
    if (!opts.check && !opts.out) throw new Error('--out <licenses folder> (or --check)');
    return opts;
}

const read = (file) => fs.readFileSync(file, 'utf8').replace(/^﻿/, '').replace(/\r\n?/g, '\n');
const hash = (text) => crypto.createHash('sha256').update(text).digest('hex');
const filesIn = (dir) => fs.readdirSync(dir, { withFileTypes: true }).filter((d) => d.isFile()).map((d) => d.name).sort();

function decodeXml(s) {
    return s.replace(/&#x([0-9a-f]+);/gi, (_, h) => String.fromCodePoint(parseInt(h, 16)))
        .replace(/&#(\d+);/g, (_, d) => String.fromCodePoint(Number(d)))
        .replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, '&');
}

/** The first element <name ...>text</name> of a nuspec: its attributes and its text, or null. */
function element(xml, name) {
    const m = xml.match(new RegExp(`<${name}(\\s[^>]*)?>([\\s\\S]*?)</${name}>`));
    return m ? { attrs: m[1] || '', text: decodeXml(m[2].trim()) } : null;
}

function attribute(attrs, name) {
    const m = (attrs || '').match(new RegExp(`\\b${name}="([^"]*)"`));
    return m ? decodeXml(m[1]) : null;
}

/** The licence and exception identifiers of an SPDX expression ("MIT OR Apache-2.0", "Apache-2.0 WITH LLVM-exception"). */
const spdxIds = (expression) => expression.replace(/[()]/g, ' ').split(/\s+/).filter((t) => t && !/^(AND|OR|WITH)$/i.test(t)).map((t) => t.replace(/\+$/, ''));

const templates = new Map();
function template(id) {
    if (!templates.has(id)) {
        const file = path.join(dataDir, `${id}.txt`);
        templates.set(id, /^[A-Za-z0-9.+-]+$/.test(id) && fs.existsSync(file) ? read(file).trim() : null);
    }
    return templates.get(id);
}

const curated = JSON.parse(read(path.join(dataDir, 'notices.json')));
function curatedFor(kind, id) {
    const map = curated[kind] || {};
    const key = Object.keys(map).find((k) => k.toLowerCase() === id.toLowerCase());
    return key ? map[key] : {};
}

const copyrightLine = (s) => (/^(copyright|\(c\)|©)/i.test(s.trim()) ? s.trim() : `Copyright (c) ${s.trim()}`);
const pad = (s, n) => (s.length >= n ? `${s} ` : s + ' '.repeat(n - s.length));

/**
 * One package's licence: its texts (own files, or bundled ones under its copyright line) and the problems that keep
 * the notice from being complete.
 */
function licenceOf(name, licence, ownFiles, copyright, problems) {
    const parts = [];
    if (ownFiles.length > 0) {
        for (const f of ownFiles) parts.push({ title: path.basename(f), text: read(f).trim() });
        return parts;
    }
    if (!licence) {
        problems.push(`${name}: no licence (no expression and no licence file): add its licence to packaging/licenses`);
        return parts;
    }
    const ids = spdxIds(licence);
    for (const id of ids) {
        if (!template(id)) problems.push(`${name}: licence ${id} has no bundled text: add packaging/licenses/${id}.txt (its SPDX text)`);
    }
    if (!copyright && ids.some((id) => NEEDS_COPYRIGHT.has(id))) {
        problems.push(`${name}: its ${licence} licence asks to keep the copyright notice, which the package does not state: ` +
            'add "copyright" for it to packaging/licenses/notices.json (from the licence file of its source at that release)');
    }
    for (const id of ids) if (template(id)) parts.push({ id, shared: SHARED.has(id) });
    return parts;
}

function renderPackage(lines, p) {
    lines.push(RULE, `${p.name} ${p.version}`, `Licence: ${p.licence || 'see below'}`);
    if (p.project) lines.push(`Project: ${p.project}`);
    if (p.authors) lines.push(`Authors: ${p.authors}`);
    lines.push('');
    if (p.copyright) lines.push(copyrightLine(p.copyright), '');
    for (const part of p.texts) {
        if (part.title) lines.push(`${part.title}:`, '', part.text, '');
        else if (part.shared) lines.push(`Licensed under ${part.id}: its full text is at the end of this file.`, '');
        else lines.push(template(part.id), '');
    }
    for (const n of p.notices) {
        if (n.file) lines.push(`Third-party notices of this package: ${n.file}`, '');
        else lines.push(`${n.title}:`, '', n.text, '');
    }
}

function renderShared(lines, packages) {
    const used = [...new Set(packages.flatMap((p) => p.texts.filter((t) => t.shared).map((t) => t.id)))].sort();
    for (const id of used) {
        const users = packages.filter((p) => p.texts.some((t) => t.shared && t.id === id)).map((p) => p.name);
        lines.push(RULE, `${id} - the licence of ${users.join(', ')}`, '', template(id), '');
    }
}

function write(file, lines) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    // with a byte-order mark: Notepad of Windows Server 2016/2019 reads files without one as ANSI
    fs.writeFileSync(file, '﻿' + lines.join('\n').replace(/\n{3,}/g, '\n\n').replace(/\n/g, '\r\n') + '\r\n', 'utf8');
}

// ----- NuGet packages compiled into raval.exe -------------------------------------------------------------------------

/** The package puts files into the publish output (a .dll, a native library, resources), not only build-time assets. */
function shipped(entry) {
    return ['runtime', 'native', 'runtimeTargets', 'resource'].some((kind) => Object.keys(entry[kind] || {}).some((f) => !f.endsWith('/_._')));
}

const NOTICE_FILE = /^(third[-_]?party[-_]?notices|thirdpartynotices|notice)(\.(txt|md))?$/i;
const LICENCE_FILE = /^(licen[cs]e|copying)([-._][^/]*)?$/i;

function server(opts, problems) {
    const assets = JSON.parse(read(opts.assets));
    const targets = Object.keys(assets.targets || {});
    // the installer's raval.exe is the win-x64 publish; a restore without a runtime has only the plain target
    const target = opts.target || targets.find((t) => t.endsWith('/win-x64')) || targets.find((t) => t.includes('/')) || targets[0];
    if (!target || !assets.targets[target]) throw new Error(`${opts.assets} has no target ${opts.target || ''}`);
    const rid = target.includes('/') ? target.slice(target.indexOf('/') + 1) : null;
    const folders = Object.keys(assets.packageFolders || {});
    const packageDir = (id, version) => folders.map((f) => path.join(f, id.toLowerCase(), version.toLowerCase())).find((d) => fs.existsSync(d)) || null;

    // notice files written once (by content) into dotnet\, the runtime packs' first
    const notices = new Map();
    const outputs = [];
    function noticeFile(owner, fileName, text) {
        const h = hash(text);
        if (!notices.has(h)) {
            const file = `dotnet\\${owner}-${fileName.toUpperCase().startsWith('LICEN') ? 'LICENSE' : 'THIRD-PARTY-NOTICES'}.txt`;
            notices.set(h, file);
            outputs.push({ file, text });
        }
        return notices.get(h);
    }

    const runtime = [];
    if (opts.runtime) {
        for (const fw of Object.values(assets.project?.frameworks || {})) {
            // the base runtime first: its files are the ones the others' identical files point to
            const deps = [...(fw.downloadDependencies || [])].sort((a, b) => Number(!/^Microsoft\.NETCore\./i.test(a.name)) - Number(!/^Microsoft\.NETCore\./i.test(b.name)));
            // On Windows the SDK also downloads the runtime packs of frameworks a project reference could bring in
            // (WindowsDesktop); only the frameworks the project references are published into raval.exe.
            const referenced = new Set(Object.keys(fw.frameworkReferences || {}).map((n) => n.toLowerCase()));
            for (const dep of deps) {
                const framework = /^(Microsoft\.(?:NETCore|AspNetCore|WindowsDesktop)\.App)\.Runtime\./i.exec(dep.name)?.[1];
                if (!framework) continue;
                if (referenced.size > 0 && !/^Microsoft\.NETCore\.App$/i.test(framework) && !referenced.has(framework.toLowerCase())) continue;
                if (rid && !dep.name.toLowerCase().endsWith(`.${rid.toLowerCase()}`)) continue;
                const version = String(dep.version).replace(/[[\]()\s]/g, '').split(',')[0];
                const dir = packageDir(dep.name, version);
                if (!dir) { problems.push(`runtime pack ${dep.name} ${version}: not in the NuGet packages folder`); continue; }
                const files = filesIn(dir);
                const licence = files.find((f) => /^license(\.txt)?$/i.test(f));
                const tpn = files.find((f) => NOTICE_FILE.test(f));
                if (!licence || !tpn) { problems.push(`runtime pack ${dep.name} ${version}: no LICENSE.TXT or THIRD-PARTY-NOTICES.TXT in ${dir}`); continue; }
                runtime.push({ name: dep.name, version, licence: noticeFile(dep.name, licence, read(path.join(dir, licence))), notices: noticeFile(dep.name, tpn, read(path.join(dir, tpn))) });
            }
        }
        if (runtime.length === 0) problems.push(`${opts.assets} names no .NET runtime pack: run this on the assets file of \`dotnet publish -r win-x64 --self-contained\``);
    }

    const packages = [];
    for (const [key, entry] of Object.entries(assets.targets[target])) {
        if (entry.type !== 'package' || !shipped(entry)) continue;
        const [id, version] = key.split('/');
        const name = `${id} ${version}`;
        const dir = packageDir(id, version);
        if (!dir) { problems.push(`${name}: not in the NuGet packages folder (${folders.join(', ') || 'none in the assets file'})`); continue; }
        const files = filesIn(dir);
        const nuspecName = files.find((f) => f.toLowerCase().endsWith('.nuspec'));
        if (!nuspecName) { problems.push(`${name}: no .nuspec in ${dir}`); continue; }
        const nuspec = read(path.join(dir, nuspecName));
        const meta = curatedFor('nuget', id);
        const license = element(nuspec, 'license');
        const type = license ? attribute(license.attrs, 'type') : null;
        let licence = type === 'expression' ? license.text : null;
        const own = [];
        if (type === 'file') {
            const f = path.join(dir, ...license.text.split(/[\\/]/));
            if (fs.existsSync(f)) own.push(f);
            else problems.push(`${name}: its licence file ${license.text} is missing from ${dir}`);
            licence = `see ${license.text}`;
        } else if (!licence) {
            // the old <licenseUrl> only: the package must carry its licence file
            const f = files.find((n) => LICENCE_FILE.test(n));
            if (f) { own.push(path.join(dir, f)); licence = `see ${f}`; }
        }
        const copyright = meta.copyright || element(nuspec, 'copyright')?.text || null;
        const p = {
            name: id, version, licence, copyright,
            authors: element(nuspec, 'authors')?.text || null,
            project: element(nuspec, 'projectUrl')?.text || attribute(nuspec.match(/<repository\s[^>]*>/)?.[0], 'url') || null,
            texts: licenceOf(name, licence, own, copyright, problems),
            notices: [],
        };
        for (const f of files.filter((n) => NOTICE_FILE.test(n))) p.notices.push({ file: noticeFile(id, f, read(path.join(dir, f))) });
        if (meta.notice) {
            const f = path.join(dataDir, ...meta.notice.split('/'));
            if (fs.existsSync(f)) p.notices.push({ title: `Notices of components inside ${id}`, text: read(f).trim() });
            else problems.push(`${name}: notices.json names ${meta.notice}, which is missing`);
        }
        packages.push(p);
    }
    if (packages.length === 0) problems.push(`${opts.assets} (${target}) lists no package that is published`);
    packages.sort((a, b) => a.name.localeCompare(b.name, 'en'));
    const embedded = embeddedFiles(assets, problems);

    const lines = [
        `${opts.product} - the NuGet packages compiled into raval.exe and their licences`,
        `Generated at build time from ${path.basename(opts.assets)} (target ${target}) and the packages' own metadata and files.`,
        '',
        pad('Package', 45) + pad('Version', 12) + pad('Licence', 16) + 'Copyright',
        ...packages.map((p) => pad(p.name, 45) + pad(p.version, 12) + pad(p.licence || '?', 16) + (p.copyright ? copyrightLine(p.copyright) : (p.authors ? `authors: ${p.authors}` : ''))),
        '',
    ];
    if (embedded.length > 0) lines.push('Files of others built into raval.exe:', ...embedded.map((e) => `  ${e.file}: ${e.name}, ${e.licence}`), '');
    if (runtime.length > 0) {
        lines.push(`The .NET runtime inside raval.exe (self-contained) and its third-party notices:`);
        for (const r of runtime) lines.push(`  ${r.name} ${r.version}: ${r.licence}, ${r.notices}`);
        lines.push('');
    }
    for (const p of packages) renderPackage(lines, p);
    for (const e of embedded)
        lines.push(RULE, `${e.file} - ${e.name}`, `Version: ${e.version}`, `Licence: ${e.licence}`, `Source: ${e.source}`, '', copyrightLine(e.copyright), '', e.text, '');
    renderShared(lines, packages);
    return { files: [{ file: 'server-packages.txt', lines }, ...outputs.map((o) => ({ file: o.file, text: o.text }))], count: packages.length, runtime: runtime.length };
}

/**
 * The files of others compiled into raval.exe as resources (notices.json 'embedded', keyed by their path in the server project
 * the assets file was restored for), each with its source, licence, copyright line and licence text. A listed file that is
 * missing, one without its text, and a font in Resources/Fonts that is not listed are problems. An assets file of no project
 * (a test's) has none.
 */
function embeddedFiles(assets, problems) {
    const projectPath = assets.project?.restore?.projectPath;
    if (!projectPath) return [];
    const projectDir = path.dirname(projectPath);
    const listed = curated.embedded || {};
    const files = [];
    for (const [file, e] of Object.entries(listed)) {
        if (!fs.existsSync(path.join(projectDir, ...file.split('/')))) problems.push(`${file}: listed in notices.json 'embedded' but not in ${projectDir}`);
        for (const key of ['name', 'version', 'licence', 'copyright', 'source', 'text'])
            if (!e[key]) problems.push(`${file}: notices.json gives it no '${key}'`);
        const text = e.text && fs.existsSync(path.join(dataDir, e.text)) ? read(path.join(dataDir, e.text)).trim() : null;
        if (e.text && text === null) problems.push(`${file}: its licence text packaging/licenses/${e.text} is missing`);
        files.push({ ...e, file, copyright: e.copyright || '', text: text ?? '' });
    }
    const fonts = path.join(projectDir, 'Resources', 'Fonts');
    if (fs.existsSync(fonts))
        for (const f of filesIn(fonts))
            if (!listed[`Resources/Fonts/${f}`]) problems.push(`Resources/Fonts/${f}: a font without its source and licence in notices.json 'embedded'`);
    return files;
}

// ----- npm packages of the web app ------------------------------------------------------------------------------------

function npmLicence(pkg) {
    if (typeof pkg.license === 'string') return pkg.license;
    if (pkg.license && typeof pkg.license.type === 'string') return pkg.license.type;
    if (Array.isArray(pkg.licenses)) return pkg.licenses.map((l) => (typeof l === 'string' ? l : l.type)).filter(Boolean).join(' OR ') || null;
    return null;
}

function npmAuthor(pkg) {
    const a = pkg.author;
    if (typeof a === 'string') return a.replace(/\s*[<(].*$/, '').trim() || null;
    return a && typeof a.name === 'string' ? a.name : null;
}

function web(opts, problems) {
    const lock = JSON.parse(read(opts.lock));
    const root = path.dirname(path.resolve(opts.lock));
    const packages = [];
    for (const [key, entry] of Object.entries(lock.packages || {})) {
        if (!key || !key.includes('node_modules/') || entry.dev || entry.devOptional || entry.link || !entry.version) continue;
        const id = key.slice(key.lastIndexOf('node_modules/') + 'node_modules/'.length);
        const name = `${id} ${entry.version}`;
        const dir = path.join(root, ...key.split('/'));
        if (!fs.existsSync(path.join(dir, 'package.json'))) {
            // an optional dependency for another platform is not installed, and so not built into wwwroot
            if (!entry.optional) problems.push(`${name}: not installed in ${dir} (run npm ci in the web folder first)`);
            continue;
        }
        const pkg = JSON.parse(read(path.join(dir, 'package.json')));
        const meta = curatedFor('npm', id);
        const files = filesIn(dir);
        const licence = entry.license || npmLicence(pkg);
        const own = files.filter((f) => LICENCE_FILE.test(f) || /^(unlicense|ofl)(\.[a-z]+)?$/i.test(f)).map((f) => path.join(dir, f));
        const author = npmAuthor(pkg);
        const copyright = meta.copyright || (own.length === 0 && author ? author : null);
        packages.push({
            name: id, version: entry.version, licence, copyright: own.length === 0 ? copyright : null,
            authors: null, project: null,
            texts: licenceOf(name, own.length === 0 && licence && /^SEE LICEN[CS]E IN /i.test(licence) ? null : licence, own, copyright, problems),
            notices: files.filter((f) => NOTICE_FILE.test(f)).map((f) => ({ title: f, text: read(path.join(dir, f)).trim() })),
        });
    }
    if (packages.length === 0) problems.push(`${opts.lock} lists no production package`);
    packages.sort((a, b) => a.name.localeCompare(b.name, 'en'));
    const data = bundledData(root, problems);
    const lines = [
        `${opts.product} - the packages of the web application (wwwroot) and their licences`,
        `Generated at build time from ${path.basename(opts.lock)} (production dependencies) and the licence files of the installed packages.`,
        '',
        pad('Package', 50) + pad('Version', 14) + 'Licence',
        ...packages.map((p) => pad(p.name, 50) + pad(p.version, 14) + (p.licence || '?')),
        '',
        'Data files built into wwwroot:',
        ...data.map((d) => `  ${d.served}: ${d.name}, ${d.licence}`),
        '',
    ];
    for (const p of packages) renderPackage(lines, p);
    for (const d of data)
        lines.push(RULE, `${d.served} - ${d.name}`, `Version: ${d.version}`, `Licence: ${d.licence}`, `Source: ${d.source}`, '', d.text, '');
    renderShared(lines, packages);
    return { files: [{ file: 'web-packages.txt', lines }], count: packages.length };
}

/**
 * The data files of others the web app bundles (notices.json 'data', keyed by their path in the web folder): each one with
 * its source, licence and licence text. A listed file that is missing, one without its text, and a map in public/maps that
 * is not listed are problems.
 */
function bundledData(webRoot, problems) {
    const listed = curated.data || {};
    const data = [];
    for (const [file, d] of Object.entries(listed)) {
        if (!fs.existsSync(path.join(webRoot, ...file.split('/')))) problems.push(`${file}: listed in notices.json but not in ${webRoot}`);
        for (const key of ['name', 'version', 'licence', 'source', 'text'])
            if (!d[key]) problems.push(`${file}: notices.json gives it no '${key}'`);
        const text = d.text && fs.existsSync(path.join(dataDir, d.text)) ? read(path.join(dataDir, d.text)).trim() : null;
        if (d.text && text === null) problems.push(`${file}: its licence text packaging/licenses/${d.text} is missing`);
        data.push({ ...d, served: file.replace(/^public\//, ''), text: text ?? '' });
    }
    const maps = path.join(webRoot, 'public', 'maps');
    if (fs.existsSync(maps))
        for (const f of filesIn(maps))
            if (!listed[`public/maps/${f}`]) problems.push(`public/maps/${f}: a map without its source and licence in notices.json 'data'`);
    return data;
}

// ----- main -------------------------------------------------------------------------------------------------------------

function main() {
    let opts;
    try { opts = parseArgs(process.argv.slice(2)); }
    catch (e) {
        console.error(`third-party-notices: ${e.message}`);
        console.error('usage: node third-party-notices.mjs server --assets FILE [--runtime] | web --lock FILE, then --out DIR or --check [--product NAME]');
        return 2;
    }
    const problems = [];
    const result = opts.mode === 'server' ? server(opts, problems) : web(opts, problems);
    if (problems.length > 0) {
        for (const p of problems) console.error(`ERROR ${p}`);
        console.error(`third-party-notices: ${problems.length} problem(s): the ${opts.mode} notices are not complete`);
        return 1;
    }
    if (!opts.check) {
        for (const f of result.files) write(path.join(opts.out, ...f.file.split('\\')), f.lines ?? f.text.trim().split('\n'));
    }
    console.log(`third-party-notices: ${opts.mode}: ${result.count} packages${result.runtime ? `, ${result.runtime} runtime packs` : ''}${opts.check ? ' (checked)' : ` -> ${result.files.map((f) => f.file).join(', ')}`}`);
    return 0;
}

process.exitCode = main();
