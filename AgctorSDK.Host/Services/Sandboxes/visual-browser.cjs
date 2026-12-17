// Embedded by AGCTOR and executed ONLY in the offline guest. No npm install,
// host browser, project-provided automation scripts or remote debugging port.
'use strict';
const fs = require('node:fs');
const http = require('node:http');
const path = require('node:path');
const { spawn } = require('node:child_process');
const { setTimeout: sleep } = require('node:timers/promises');
const target = JSON.parse(process.argv[2]);
const origin = 'http://127.0.0.1:4173';
const root = path.resolve(target.directory || '.');
let app, browser, server, stage = 'browser';

function executable() {
    const base = '/ms-playwright';
    const paths = ['/usr/bin/chromium', '/usr/bin/chromium-browser', '/usr/bin/google-chrome'];
    if (fs.existsSync(base)) {
        for (const dir of fs.readdirSync(base).filter(n => n.startsWith('chromium'))) {
            const folder = path.join(base, dir);
            if (!fs.statSync(folder).isDirectory()) continue;
            for (const child of fs.readdirSync(folder)) {
                for (const file of ['chrome', 'headless_shell', 'chrome-headless-shell'])
                    paths.push(path.join(folder, child, file));
            }
        }
    }
    const found = paths.find(p => fs.existsSync(p) && fs.statSync(p).isFile());
    if (!found) throw Error();
    return found;
}

function serve() {
    const mime = { '.js':'text/javascript', '.mjs':'text/javascript', '.css':'text/css',
        '.html':'text/html', '.json':'application/json', '.txt':'text/plain' };
    server = http.createServer((req, res) => {
        try {
            let name = decodeURIComponent(new URL(req.url, origin).pathname);
            if (target.app === 'diagram' && name === target.route) name = '/index.html';
            const file = path.resolve(root, '.' + (name.endsWith('/') ? name + 'index.html' : name));
            if (!file.startsWith(root + '/') || !fs.statSync(file).isFile()) throw Error();
            const body = fs.readFileSync(file);
            res.writeHead(200, { 'Content-Type': mime[path.extname(file)] || 'application/octet-stream' });
            res.end(body);
        } catch { res.writeHead(404).end(); }
    });
    server.listen(4173, '127.0.0.1');
}

async function launch() {
    if (target.app === 'static' || target.app === 'diagram') serve();
    else {
        const dotnet = target.app === 'dotnet';
        const args = dotnet ? ['run','--project','./' + target.entry,'--no-launch-profile','--','--urls',origin]
            : ['run', target.app];
        if (target.app === 'dev') {
            const cmd = JSON.parse(fs.readFileSync(path.join(root, 'package.json'), 'utf8')).scripts.dev;
            if (/\bvite\b/.test(cmd)) args.push('--','--host','127.0.0.1','--port','4173','--strictPort');
        }
        app = spawn(dotnet ? 'dotnet' : 'npm', args, {
            cwd: root, stdio: 'ignore', env: { ...process.env, PORT:'4173', HOST:'127.0.0.1',
                BROWSER:'none', ASPNETCORE_URLS:origin, npm_config_offline:'true', DOTNET_NOLOGO:'true',
                NuGetAudit:'false' }
        });
        app.on('error', () => process.exit(42));
    }
    for (let i=0; i<300; i++) {
        if (app && app.exitCode !== null) throw Error();
        try {
            const response = await fetch(origin + target.route, { redirect:'manual', signal:AbortSignal.timeout(1000) });
            await response.body?.cancel();
            if (response.ok && response.headers.get('content-type')?.includes('text/html')) return;
            if (response.status >= 300 && response.status < 500) break;
        } catch { /* Still starting. */ }
        await sleep(200);
    }
    throw Error();
}

// Chrome DevTools Protocol over inherited pipes. Chromium has no access to
// the host. The unprivileged disposable VM/container is the isolation boundary.
function connect(bin) {
    browser = spawn(bin, ['--headless','--no-sandbox','--disable-dev-shm-usage','--disable-gpu',
        '--no-first-run','--disable-background-networking','--disable-extensions','--disable-sync',
        '--user-data-dir=/tmp/agctor-browser','--remote-debugging-pipe','about:blank'],
        { stdio:['ignore','ignore','ignore','pipe','pipe'] });
    const pending = new Map();
    let buffer = '', next = 0;
    browser.on('error', () => process.exit(41));
    browser.on('exit', () => process.exit(41));
    browser.stdio[3].on('error', () => process.exit(41));
    browser.stdio[4].setEncoding('utf8').on('data', data => {
        buffer += data;
        if (buffer.length > 8 * 1024 * 1024) process.exit(43);
        const parts = buffer.split('\0');
        buffer = parts.pop();
        for (const part of parts) {
            const { id, result, error } = JSON.parse(part);
            const task = pending.get(id);
            if (!task) continue;
            pending.delete(id);
            if (error) task.reject(Error());
            else task.resolve(result);
        }
    });
    return (method, params, sessionId) => new Promise((resolve, reject) => {
        const id = ++next;
        pending.set(id, {resolve, reject});
        browser.stdio[3].write(JSON.stringify({id, method, params, sessionId}) + '\0');
    });
}

async function capture() {
    const bin = executable();
    stage = 'app';
    await launch();
    stage = 'browser';
    const send = connect(bin);
    const {targetId} = await send('Target.createTarget', {url:'about:blank'});
    const {sessionId} = await send('Target.attachToTarget', {targetId,flatten:true});
    const call = (method, params = {}) => send(method, params, sessionId);
    const {width, height, route} = target;
    const url = origin + route;
    await call('Emulation.setDeviceMetricsOverride', {width,height,deviceScaleFactor:1,mobile:width<600});
    stage = 'render';
    const nav = await call('Page.navigate', {url});
    if (nav.errorText) throw Error();
    for (let i=0; i<100; i++) {
        await sleep(125);
        const ready = target.app === 'diagram'
            ? "!!document.querySelector('.pm-diagram-visual svg') && !!document.querySelector('.pm-diagram-toolbar')"
            : "!!(document.body?.childElementCount || document.body?.innerText.trim())";
        const {result} = await call('Runtime.evaluate', {
            expression: "document.readyState === 'complete' && document.fonts.status === 'loaded' && " + ready
        }).catch(() => ({}));
        if (!result?.value) continue;
        await sleep(600);
        const {frameTree} = await call('Page.getFrameTree');
        if (frameTree.frame.url !== url || frameTree.frame.mimeType !== 'text/html') throw Error();
        const {data} = await call('Page.captureScreenshot', {format:'jpeg', quality:88, fromSurface:true});
        if (!data || data.length > 2800000) throw Error();
        await new Promise(resolve => process.stdout.write('AGCTOR_SCREEN:' + data + '\n', resolve));
        return;
    }
    throw Error();
}

capture().then(() => process.exit(0), () => process.exit(stage === 'browser' ? 41 : stage === 'app' ? 42 : 43));
