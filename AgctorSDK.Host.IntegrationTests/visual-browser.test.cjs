// node --test AgctorSDK.Host.IntegrationTests/visual-browser.test.cjs
// Drive the embedded guest against a fake Chromium pipe. No browser, app, or VM is launched.
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { EventEmitter } = require('node:events');
const vm = require('node:vm');
const driver = require('node:fs').readFileSync(require.resolve('../AgctorSDK.Host/Services/Sandboxes/visual-browser.cjs'), 'utf8');

async function run(scenario) {
    const target = {app:'static', route:'/index.html', width:1280, height:800, inspect:true,
        fullscreen:true, responsive:true, extraRoutes:'/other.html'};
    let output = '', done, url, expanded = false, clicks = 0;
    const exit = new Promise(resolve => done = resolve);
    const process = {argv:['node','driver',JSON.stringify(target)], exit:done,
        stdout:{write:(text, finish) => {output += text; finish();}}};
    const element = {
        localName:'button', id:'zoom', innerText:'Fullscreen', classList:[],
        matches:() => false, closest:selector => selector.startsWith('button') ? element : null,
        getBoundingClientRect:() => ({x:10,y:20,left:10,top:20,width:100,height:30,right:110,bottom:50}),
        getAttribute:() => null
    };
    const page = {
        innerWidth:1280, innerHeight:800, getComputedStyle:() => ({visibility:'visible',opacity:'1'}),
        document:{querySelectorAll:selector => selector === 'body *' ? [] :
            scenario === 'ambiguous' ? [element, element] : [element], elementFromPoint:() => element}
    };
    const pipe = new EventEmitter(), receive = new EventEmitter();
    receive.setEncoding = () => receive;
    pipe.write = msg => {
        const {id, method, params} = JSON.parse(msg.slice(0,-1));
        let result = {};
        if (method === 'Target.createTarget') result.targetId = 'page';
        if (method === 'Target.attachToTarget') result.sessionId = 'session';
        if (method === 'Page.navigate') url = params.url;
        if (method === 'Page.getFrameTree')
            result.frameTree = {frame:{url:scenario === 'redirect' ? 'https://example.org' : url,mimeType:'text/html'}};
        if (method === 'Page.captureScreenshot') result.data = 'AA==';
        if (method === 'Input.dispatchMouseEvent' && params.type === 'mouseReleased') {
            clicks++; expanded = true;
        }
        if (method === 'Input.dispatchKeyEvent' && params.key === 'Escape' && scenario !== 'stuck') expanded = false;
        if (method === 'Runtime.evaluate') {
            page.document.fullscreenElement = expanded ? element : null;
            result.result = {value: params.expression.startsWith('document.readyState') ? true :
                vm.runInNewContext(params.expression, page)};
        }
        receive.emit('data',JSON.stringify({id,result}) + '\0');
    };
    const mocks = {
        'node:fs':{existsSync:p => p === '/usr/bin/chromium',statSync:() => ({isFile:()=>true})},
        'node:http':{createServer:() => ({listen:(_,host) => assert.equal(host,'127.0.0.1')})},
        'node:child_process':{spawn:() => Object.assign(new EventEmitter(), {stdio:[,,,pipe,receive]})},
        'node:timers/promises':{setTimeout:async()=>{}}
    };
    vm.runInNewContext(driver, {require:key=>mocks[key] || require(key),process,AbortSignal,
        fetch:async()=>({ok:true,headers:{get:()=>'text/html'}})});
    const code = await exit;
    return {code, clicks, frames:output && JSON.parse(output.slice('AGCTOR_GALLERY:'.length))};
}

test('records genuine click, Escape, alternate viewport and extra route separately', async () => {
    const {code,clicks,frames} = await run('ok');
    assert.equal(code,0);
    assert.equal(clicks,2);
    assert.deepEqual(frames.map(f=>f.step),['page','fullscreen','escape','alternate','alternate-fullscreen','alternate-escape','page']);
    assert.equal(frames[4].success,true);
    assert.equal(frames[5].success,true);
    assert.equal(frames[0].boxes[0].toggle,true);
    assert.equal(frames[1].success,true);
    assert.equal(frames[2].success,true);
    assert.equal(frames.at(-1).route,'/other.html');
});
test('failure to exit stays failed, ambiguous controls and redirects never trigger clicks',async () => {
    assert.equal((await run('stuck')).frames[2].success,false);
    const ambiguous = await run('ambiguous');
    assert.equal(ambiguous.clicks,0);
    assert.equal(ambiguous.frames.length,3);
    const redirected = await run('redirect');
    assert.equal(redirected.clicks,0);
    assert.equal(redirected.code,43);
    assert.equal(redirected.frames,'');
});
