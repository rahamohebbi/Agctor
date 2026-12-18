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
    const evaluate = async expression => {
        const response = await call('Runtime.evaluate', {expression, returnByValue:true});
        if (response.exceptionDetails) throw Error();
        return response.result.value;
    };
    const frames = [];
    let size = 0;
    async function verifyLocation(url) {
        const {frameTree} = await call('Page.getFrameTree');
        if (frameTree.frame.url !== url || frameTree.frame.mimeType !== 'text/html') throw Error();
    }
    async function shot(route, step, success) {
        await verifyLocation(origin + route);
        const boxes = target.inspect ? await evaluate('(' + inspect.toString() + ')()') : [];
        const {data} = await call('Page.captureScreenshot', {format:'jpeg', quality:88, fromSurface:true});
        await verifyLocation(origin + route);
        if (!data || data.length > 2796200) throw Error();
        const frame = {route, step, jpeg:data, boxes, success};
        size += JSON.stringify(frame).length + 1;
        if (size > 7900000) throw Error();
        frames.push(frame);
        return boxes;
    }
    async function open(route, width, height, step) {
        const url = origin + route;
        if (route !== target.route) {
            const response = await fetch(url, {redirect:'manual', signal:AbortSignal.timeout(2500)});
            await response.body?.cancel();
            if (!response.ok || !response.headers.get('content-type')?.includes('text/html')) throw Error();
        }
        await call('Emulation.setDeviceMetricsOverride', {width,height,deviceScaleFactor:1,mobile:width<600});
        const nav = await call('Page.navigate', {url});
        if (nav.errorText) throw Error();
        for (let i=0; i<100; i++) {
            await sleep(125);
            const ready = target.app === 'diagram'
                ? "!!document.querySelector('.pm-diagram-visual svg') && !!document.querySelector('.pm-diagram-toolbar')"
                : "!!(document.body?.childElementCount || document.body?.innerText.trim())";
            if (!await evaluate("document.readyState === 'complete' && document.fonts.status === 'loaded' && " + ready).catch(() => false)) continue;
            await sleep(500);
            return shot(route, step);
        }
        throw Error();
    }
    async function exercise(boxes, prefix = '') {
        const toggles = boxes.filter(b => b.toggle);
        if (!target.fullscreen || toggles.length !== 1) return;
        const box = toggles[0];
        const point = {x:box.x + box.width/2, y:box.y + box.height/2};
        if (!Number.isFinite(point.x) || !Number.isFinite(point.y)) return;
        const measure = () => evaluate('(' + fullscreenState.toString() + ')(' + point.x + ',' + point.y + ')');
        const start = await measure();
        if (!start.hit || start.full) return;
        await verifyLocation(origin + target.route);
        for (const type of ['mousePressed','mouseReleased'])
            await call('Input.dispatchMouseEvent', {...point,type,button:'left',clickCount:1});
        await sleep(450);
        const expanded = await measure();
        await shot(target.route, prefix + 'fullscreen', expanded.full);
        for (const type of ['keyDown','keyUp'])
            await call('Input.dispatchKeyEvent', {type,key:'Escape',code:'Escape',windowsVirtualKeyCode:27});
        await sleep(450);
        const restored = await measure();
        await shot(target.route, prefix + 'escape', expanded.full && !restored.full && restored.hit &&
            start.rect.every((v,i) => Math.abs(v-restored.rect[i]) <= 3));
    }
    stage = 'render';
    const boxes = await open(target.route, target.width, target.height, 'page');
    if (!target.inspect) {
        await new Promise(resolve => process.stdout.write('AGCTOR_SCREEN:' + frames[0].jpeg + '\n', resolve));
        return;
    }
    // No selectors, JavaScript or action sequences from the model. Only exercise a
    // unique visible fullscreen control. Missing states are reported by the host.
    await exercise(boxes).catch(() => {});
    if (target.responsive) {
        const mobile = target.width !== 390;
        await open(target.route, mobile ? 390 : 1280, mobile ? 844 : 800, 'alternate')
            .then(view => exercise(view, 'alternate-')).catch(() => {});
    }
    for (const route of target.extraRoutes.split(',').filter(Boolean))
        await open(route, target.width, target.height, 'page').catch(() => {});
    await new Promise(resolve => process.stdout.write('AGCTOR_GALLERY:' + JSON.stringify(frames) + '\n', resolve));
}

// These functions are serialized into the page. Never copy field values, HTML,
// accessible text or URLs into the output. Match labels via opaque fingerprints.
function inspect() {
    const out = [], seen = new Map();
    const nodes = document.querySelectorAll('button,[role="button"],a[href],input,select,textarea,label,h1,h2,h3,p,img,svg,nav,header,footer,dialog,section,[role="toolbar"],[data-testid]');
    for (const el of nodes) {
        if (out.length === 160) break;
        const r = el.getBoundingClientRect(), style = getComputedStyle(el);
        const x = Math.max(0, Math.floor(r.left)), y = Math.max(0, Math.floor(r.top));
        const width = Math.min(innerWidth, Math.ceil(r.right))-x, height = Math.min(innerHeight, Math.ceil(r.bottom))-y;
        if (width < 4 || height < 4 || style.visibility !== 'visible' || style.opacity === '0' || el.closest('[hidden]')) continue;
        const tag = el.matches('[role="button"]') ? 'button' : el.localName;
        const label = [el.getAttribute('aria-label'), el.getAttribute('title'), el.innerText?.slice(0,80)].filter(Boolean);
        const hook = [el.id, el.getAttribute('data-testid'), ...el.classList].find(s => s && /^[a-zA-Z][\w-]{1,63}$/.test(s));
        const toggle = tag === 'button' && !el.disabled && !el.closest('form,a') &&
            label.some(s => /^(?:(?:enter|toggle|open|view|show|expand to)\s+)?(?:diagram\s+)?full[\s-]?screen(?:\s+(?:diagram|mode|view))?$/i.test(s.trim()));
        const id = tag + '|' + (el.id || el.getAttribute('data-testid') || label[0] || hook || '');
        let hash = 2166136261;
        for (const c of id.slice(0,120)) hash = Math.imul(hash ^ c.charCodeAt(0), 16777619);
        const number = seen.get(hash) || 0;
        seen.set(hash, number+1);
        out.push({x,y,width,height,tag,key:(hash>>>0).toString(16)+'-'+number,hook,toggle,
            overflow: r.right > innerWidth+3 && document.documentElement.scrollWidth > innerWidth+3 &&
                !el.closest('[aria-hidden="true"]') && !['svg','img'].includes(tag)});
    }
    return out;
}

function fullscreenState(x,y) {
    const hit = document.elementFromPoint(x,y)?.closest('button,[role="button"]');
    const rect = hit?.getBoundingClientRect();
    const control = hit && [hit.innerText, hit.title, hit.getAttribute('aria-label')].some(s => s && /full[\s-]?screen/i.test(s));
    const full = !!document.fullscreenElement || Array.from(document.querySelectorAll('body *')).some(el => {
        const style = getComputedStyle(el);
        if (style.position !== 'fixed' || style.visibility !== 'visible' || style.opacity === '0') return false;
        const r = el.getBoundingClientRect();
        return Math.abs(r.left) <= 5 && Math.abs(r.top) <= 5 && r.width >= innerWidth*.96 && r.height >= innerHeight*.96;
    });
    return {full, hit:!!control && !hit.closest('form,a') && !hit.disabled, rect:rect ? [rect.x,rect.y,rect.width,rect.height] : []};
}

capture().then(() => process.exit(0), () => process.exit(stage === 'browser' ? 41 : stage === 'app' ? 42 : 43));
