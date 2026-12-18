// Only sanitized, run-scoped images enter the inspector. No guest HTML is rendered.
'use strict';
window.codingInspector = function ({card, summary, run, make, button, api, refine, focus}) {
    const check = run.state.visual, frames = check.frames, tests = check.tests || [];
    const pages = frames.filter(f => f.step === 'page');
    const marks = f => f.marks || [];
    const kind = {control:'Detected', added:'Added', modified:'Modified', fix:'Fix area', removed:'Removed', issue:'Check overflow', region:'Selection'};
    const device = f => f.width < 600 ? 'Mobile' : 'Desktop';
    const title = f => ({page:f.route, alternate:device(f),
        'alternate-fullscreen':device(f)+' · Click', 'alternate-escape':device(f)+' · Escape',
        fullscreen:'After click', escape:'After Escape'})[f.step];
    const plural = (n, word) => n + ' ' + word + (n === 1 ? '' : 's');
    const describe = f => f.browserVerified ? '✓ Browser verified' : f.status === 'passed' ? '✓ Passed' : f.status === 'failed' ? '× Failed' :
        f.status === 'captured' ? 'Captured' : 'Needs review';
    const info = [plural(pages.length,'page'), plural(frames.length,'view')];
    if (pages.some(f => f.newPage)) info.push(pages.filter(f => f.newPage).length + ' new');
    if (tests.length) info.push(tests.filter(t => t.status === 'passed').length + '/' + tests.length + ' checks passed');
    summary.querySelector('span').textContent = info.join(' · ');
    const gallery = make('div','','vi-gallery');
    // Share each fetch between the thumbnail, filmstrip and detail panel.
    const pending = new Map();
    function get(key) {
        if (!pending.has(key)) pending.set(key, api('/runs/' + run.id + '/screenshot/' + key).then(({jpeg}) => {
            if (!jpeg) throw Error();
            return 'data:image/jpeg;base64,' + jpeg;
        }).catch(e => { pending.delete(key); throw e; }));
        return pending.get(key);
    }
    function badge(f) {
        const status = make('span', describe(f), 'vi-verdict');
        status.dataset.status = f.status;
        return status;
    }
    function thumb(f, click) {
        const pick = button('', click);
        pick.className = 'vi-thumb';
        const img = make('img','');
        img.alt = '';
        const label = make('span', title(f));
        pick.append(img, label, badge(f));
        if (f.newPage && f.step === 'page') pick.append(make('b','New page'));
        else if (pages.length <= 3 && marks(f).length) pick.append(make('b',plural(marks(f).length,'area')));
        get(f.capture).then(url => img.src = url).catch(() => img.alt = 'Preview unavailable');
        return pick;
    }
    card.append(gallery);
    const actions = make('div','','cc-actions');
    actions.append(button('View screenshots', () => open(frames[0]), true));
    const comparable = frames.find(f => f.before);
    if (comparable) actions.append(button('Compare changes', () => open(comparable, 'Compare')));
    card.append(actions);
    card.ontoggle = () => {
        gallery.replaceChildren();
        if (!card.open) pending.clear();
        if (card.open) for (const f of frames) gallery.append(thumb(f, () => open(f)));
    };

    function open(initial, initialMode = 'After') {
        const dialog = make('dialog', '', 'vi-dialog');
        dialog.setAttribute('aria-label','Visual change inspector');
        const header = make('header'), toolbar = make('div','','vi-toolbar'), bar = make('div','','vi-tabs');
        const body = make('div','','vi-body'), stage = make('div','','vi-stage'), side = make('aside');
        const strip = make('nav','','vi-strip'), route = make('span','','vi-route');
        strip.setAttribute('aria-label','Captured views');
        const btn = (text, action, label = text) => {
            const b = button(text, action);
            b.className = 'vi-action';
            b.title = label;
            b.setAttribute('aria-label', label);
            return b;
        };
        const close = btn('✕', () => dialog.close(), 'Close inspector');
        close.autofocus = true;
        header.append(make('b','Visual inspector'), route, btn('Download', download, 'Download this view as PNG'), close);
        const modes = ['After','Before','Compare','Slider','Difference'];
        const tabs = modes.map(name => btn(name, () => { mode = name; draw(); }));
        bar.append(...tabs);
        const toggle = btn('Highlights', () => { show = !show; draw(); });
        const fit = btn('Fit', () => { zoom = 1; layout(); }, 'Fit to viewport');
        toolbar.append(bar, toggle, btn('−', () => scale(.8), 'Zoom out'), fit, btn('+', () => scale(1.25), 'Zoom in'));
        const note = make('p', '', 'vi-message');
        note.setAttribute('role','status');
        const views = make('div','','vi-views');
        const slider = make('input','','vi-slider');
        slider.type = 'range'; slider.min = 0; slider.max = 100; slider.value = 50;
        slider.setAttribute('aria-label','Before and after split');
        const canvasArea = make('div','','vi-scroll');
        canvasArea.append(views);
        stage.append(canvasArea, slider, note);
        body.append(stage, side);
        dialog.append(header, toolbar, body, strip);
        document.getElementById('coding').append(dialog);
        let frame, mode, images, generation = 0, zoom = 1, show = true, selected, drag, grouped;
        const rows = frames.map(f => thumb(f, () => select(f, f.before ? mode : 'After')));
        strip.append(...rows);
        strip.hidden = frames.length < 2;
        const observer = window.ResizeObserver && new ResizeObserver(layout);
        observer?.observe(canvasArea);
        dialog.onclose = () => { generation++; observer?.disconnect(); dialog.remove(); };
        dialog.showModal();
        select(initial, initialMode);

        async function select(f, view) {
            const token = ++generation;
            frame = f; selected = null; mode = view; images = null; zoom = 1; grouped = marks(f).length > 5;
            route.textContent = f.route + ' · ' + f.width + ' × ' + f.height + (check.draft ? ' · Draft' : ' · Saved');
            rows.forEach((row, i) => row.setAttribute('aria-current', String(frames[i] === f)));
            note.textContent = 'Loading view…';
            views.replaceChildren(); side.replaceChildren(); slider.hidden = true;
            tabs.forEach((tab,i) => tab.disabled = i > 0 && !f.before);
            const load = async key => {
                const img = new Image();
                img.src = await get(key);
                await img.decode();
                return img;
            };
            try {
                const after = await load(f.capture);
                const before = f.before && await load(f.before).catch(() => null);
                if (generation !== token) return;
                images = {after, before};
                if (!before) {
                    mode = 'After';
                    tabs.slice(1).forEach(b => b.disabled = true);
                }
                draw();
            } catch {
                if (generation === token) note.textContent = 'Screenshot unavailable. Reopen the latest visual check.';
            }
        }

        function layout() {
            if (!frame) return;
            const count = mode === 'Compare' ? 2 : 1;
            const width = Math.max(80, Math.min((canvasArea.clientWidth - 40 - (count-1)*12) / count,
                (canvasArea.clientHeight - 60) * frame.width / frame.height));
            views.style.setProperty('--w', Math.round(width * zoom) + 'px');
            fit.textContent = zoom === 1 ? 'Fit' : Math.round(zoom * 100) + '%';
            if (zoom === 1) canvasArea.scrollLeft = canvasArea.scrollTop = 0;
        }
        function scale(by) {
            const prior = zoom;
            zoom = Math.max(1, Math.min(6, by * zoom));
            const x = canvasArea.scrollLeft + canvasArea.clientWidth/2;
            const y = canvasArea.scrollTop + canvasArea.clientHeight/2;
            layout();
            canvasArea.scrollLeft = x*zoom/prior - canvasArea.clientWidth/2;
            canvasArea.scrollTop = y*zoom/prior - canvasArea.clientHeight/2;
        }
        canvasArea.onwheel = e => {
            if (e.ctrlKey || e.metaKey) { e.preventDefault(); scale(e.deltaY > 0 ? .8 : 1.25); }
        };
        canvasArea.onpointerdown = e => {
            if (e.button !== 0 || e.target.closest('button')) return;
            drag = {x:e.clientX, y:e.clientY, left:canvasArea.scrollLeft, top:canvasArea.scrollTop,
                layer:e.target.closest('.vi-layer'), moved:false};
            canvasArea.setPointerCapture(e.pointerId);
        };
        canvasArea.onpointermove = e => {
            if (!drag) return;
            const dx = e.clientX - drag.x, dy = e.clientY - drag.y;
            if (Math.hypot(dx,dy) > 4) drag.moved = true;
            if (drag.moved) { canvasArea.scrollLeft = drag.left-dx; canvasArea.scrollTop = drag.top-dy; }
        };
        canvasArea.onpointercancel = () => drag = null;
        canvasArea.onpointerup = e => {
            const click = drag; drag = null;
            if (!click?.layer || click.moved) return;
            const rect = click.layer.getBoundingClientRect();
            const x = (e.clientX-rect.left)/rect.width, y = (e.clientY-rect.top)/rect.height;
            const old = click.layer.dataset.side === 'before' || mode === 'Slider' && x*100 < +slider.value;
            selected = {kind:'region',label:'Selected area',before:old,
                x:Math.round(Math.max(0,Math.min(.84,x-.08))*frame.width),
                y:Math.round(Math.max(0,Math.min(.90,y-.05))*frame.height),
                width:Math.floor(.16*frame.width),height:Math.floor(.10*frame.height)};
            show = true; draw();
        };
        function canvas(image) {
            const c = make('canvas','');
            c.width = frame.width; c.height = frame.height;
            c.getContext('2d').drawImage(image,0,0);
            return c;
        }
        function difference() {
            if (images.diff) return images.diff;
            const out = canvas(images.after), ctx = out.getContext('2d');
            const pixels = ctx.getImageData(0,0,out.width,out.height);
            const prior = canvas(images.before).getContext('2d').getImageData(0,0,out.width,out.height).data;
            const data = pixels.data;
            for (let i=0;i<data.length;i+=4) {
                if (Math.abs(prior[i]-data[i])+Math.abs(prior[i+1]-data[i+1])+Math.abs(prior[i+2]-data[i+2]) <= 72)
                    data[i] = data[i+1] = data[i+2] = 244;
                else { data[i] = 169; data[i+1] = 54; data[i+2] = 201; }
            }
            ctx.putImageData(pixels,0,0);
            return images.diff = out;
        }
        function areas() {
            const all = marks(frame);
            if (!grouped) return all;
            const groups = new Map();
            for (const m of all) {
                const key = Math.floor(m.y/frame.height*3) + ':' + (m.kind === 'removed' ? 'old' : 'new') +
                    (all.length <= 15 ? ':' + m.kind : '');
                if (!groups.has(key)) groups.set(key, []);
                groups.get(key).push(m);
            }
            return Array.from(groups.values(), group => {
                if (group.length === 1) return group[0];
                const x = Math.min(...group.map(m => m.x)), y = Math.min(...group.map(m => m.y));
                const type = group.every(m => m.kind === group[0].kind) ? group[0].kind :
                    group.some(m => m.kind === 'issue') ? 'issue' : 'modified';
                return {kind:type, label:group.length + ' areas', x, y, width:Math.max(...group.map(m => m.x+m.width))-x,
                    height:Math.max(...group.map(m => m.y+m.height))-y, group};
            });
        }
        const isOld = m => m.kind === 'removed' || !!m.before;
        function choose(m) {
            if (m.group) { grouped = false; m = m.group[0]; }
            selected = m;
            if (mode !== 'Compare' && mode !== 'Difference') mode = isOld(m) ? 'Before' : 'After';
            show = true; draw();
            views.querySelector('.vi-picked')?.scrollIntoView?.({block:'nearest', inline:'nearest'});
            side.querySelector('[aria-pressed="true"]')?.focus({preventScroll:true});
        }
        function draw() {
            if (!images) return;
            if (selected && (mode === 'After' && isOld(selected) || mode === 'Before' && !isOld(selected))) selected = null;
            tabs.forEach((tab,i) => tab.setAttribute('aria-pressed', String(modes[i] === mode)));
            toggle.setAttribute('aria-pressed', String(show));
            slider.hidden = mode !== 'Slider';
            const list = areas();
            if (selected?.kind === 'region') list.push(selected);
            note.textContent = mode === 'Difference' ? 'Purple shows changed pixels above the noise threshold.' :
                mode === 'Slider' ? 'Before on the left · After on the right' : 'Click an area to refine · Zoom in and drag to pan';
            views.replaceChildren();
            function layer(which, image, name) {
                const view = make('div','','vi-layer');
                view.style.aspectRatio = frame.width + ' / ' + frame.height;
                view.dataset.side = which;
                image.draggable = false;
                image.alt = name + ' · ' + frame.route;
                view.append(image);
                if (mode === 'Slider') {
                    images.before.className = 'vi-reveal';
                    images.before.draggable = false;
                    images.before.alt = 'Before';
                    view.append(images.before,make('i','','vi-line'));
                }
                if (show) list.forEach((m,i) => {
                    if (which !== 'both' && (which === 'before') !== isOld(m)) return;
                    const marker = btn('', () => choose(m), (i+1) + ' · ' + kind[m.kind] + ' · ' + m.label);
                    marker.className = 'vi-mark' + (selected === m ? ' vi-picked' : '');
                    marker.dataset.kind = m.kind;
                    marker.append(make('span', String(i+1)));
                    Object.assign(marker.style, {left: m.x/frame.width*100+'%', top:m.y/frame.height*100+'%',
                        width:m.width/frame.width*100+'%', height:m.height/frame.height*100+'%'});
                    if (mode === 'Slider') marker.hidden = isOld(m) !== ((m.x+m.width/2)/frame.width*100 < +slider.value);
                    view.append(marker);
                });
                const panel = make('div','','vi-panel');
                panel.append(make('small',name),view); views.append(panel);
            }
            if (images.before) images.before.className = '';
            if (mode === 'Before' || mode === 'Compare') layer('before',images.before,'Before');
            if (mode === 'After' || mode === 'Compare') layer('after',images.after,'After');
            if (mode === 'Difference') layer('both',difference(),'Difference');
            if (mode === 'Slider') layer('both',images.after,'Before / After');
            slider.oninput = () => {
                views.style.setProperty('--split',slider.value+'%');
                views.querySelectorAll('.vi-mark').forEach((b,i) => {
                    const m = list[i];
                    b.hidden = isOld(m) !== ((m.x+m.width/2)/frame.width*100 < +slider.value);
                });
            };
            layout();
            side.replaceChildren();
            const status = make('div','','vi-status');
            status.append(make('b',frame.newPage ? 'New page' : title(frame)),badge(frame));
            side.append(status);
            if (frame.detail) side.append(make('p',frame.detail));
            if (!frame.before && !frame.newPage && frame.step === 'page') side.append(make('p','No matching baseline. Showing the captured page only.'));
            const actions = make('div','','vi-list');
            if (marks(frame).length > 5) actions.append(btn(grouped ? 'Show individual changes' : 'Group changes',
                () => { grouped = !grouped; selected = null; draw(); }));
            list.forEach((m,i) => {
                const row = btn('', () => choose(m), kind[m.kind] + ' · ' + m.label);
                row.className = 'vi-row'; row.dataset.kind = m.kind;
                row.setAttribute('aria-pressed', String(m === selected));
                row.append(make('span', String(i+1)), make('div',m.label), make('small',kind[m.kind]));
                actions.append(row);
            });
            if (list.length) side.append(make('h3','Highlighted areas'),actions);
            if (selected) {
                const explanation = {
                    control:'The browser found this control in the current view. See the interaction checks below.',
                    added:'This element appears in the updated view.',
                    removed:'This element was visible in the original view only.',
                    modified:'This part of the screenshot changed.',
                    fix:'This area changed during the requested fix. Check the result against your request.',
                    issue:'This element extends past the right edge of the page.'
                }[selected.kind];
                if (explanation) side.append(make('p',explanation));
                const purpose = run.state.plan?.files?.find(f => f.path === selected.source)?.instruction;
                if (purpose) side.append(make('p',purpose));
                if (selected.source) side.append(make('small','Source match · ' + selected.source));
            }
            const edit = btn(selected ? 'Refine selection' : 'Refine this view', () => prepare(selected));
            edit.classList.add('vi-refine');
            const share = make('label','','vi-share'), include = make('input','');
            include.type = 'checkbox';
            share.append(include, 'Attach screenshot to message');
            side.append(edit, share);
            const view = frame.step.startsWith('alternate') ? 'alternate' : 'page';
            const legacy = !tests.some(t => t.view) && check.approval.browser.fullscreen;
            const scoped = tests.filter(t => !t.view ? !(view === 'alternate' && legacy) :
                t.view === view && frame.route === frames[0].route);
            if (scoped.length) {
                side.append(make('h3','Browser checks'));
                for (const test of scoped) {
                    const row = make('div','','vi-test');
                    row.append(make('span',test.name),badge(test));
                    side.append(row);
                }
            }
            if (check.approval.browser.app === 'diagram') side.append(make('p','Isolated Mermaid preview · Sample diagram'));
            async function prepare(m) {
                edit.disabled = true;
                const token = generation;
                try {
                    const before = m ? isOld(m) : mode === 'Before';
                    const position = m ? m.label + ' at x ' + m.x + ', y ' + m.y + ', ' + m.width + ' × ' + m.height : 'entire view';
                    const source = check.approval.previewWarning || m?.source || run.state.changes.map(c => c.path).join(', ').slice(0,500);
                    const draft = check.draft ? 'Revisit the unmerged draft using the Visual QA findings. Original request: ' +
                        run.state.input.goal.slice(0,800) + '\n' : '';
                    const text = draft + 'Refine ' + check.approval.project + ' ' + frame.route + ' (' + frame.width + ' × ' +
                        frame.height + ', ' + (before ? 'before' : frame.step) + '). ' + position + '.\nRelated files: ' + source + '\nRequested change: ';
                    let attachment;
                    if (include.checked) {
                        const image = canvas(before ? images.before : images.after);
                        if (m) outline(image.getContext('2d'),m);
                        const blob = await new Promise(resolve => image.toBlob(resolve,'image/jpeg',.9));
                        if (!blob) throw Error();
                        attachment = new File([blob],'visual-selection.jpg',{type:'image/jpeg'});
                    }
                    if (generation !== token) return;
                    const warning = refine(text, attachment);
                    if (warning) { note.textContent = warning; return; }
                    dialog.close(); focus();
                } catch { note.textContent = 'Could not prepare the selection. Try without an attachment.'; }
                finally { edit.disabled = false; }
            }
        }
        function outline(ctx,m) {
            ctx.strokeStyle = ({added:'#0d9867',modified:'#2563eb',removed:'#d02a46',fix:'#8545db',issue:'#de7005'})[m.kind] || '#5945e6';
            ctx.lineWidth = 3;
            ctx.setLineDash(isOld(m) ? [6,4] : []);
            ctx.strokeRect(m.x+1,m.y+1,m.width-2,m.height-2);
        }
        function download() {
            if (!images) return;
            const out = canvas(images.after), w = out.width;
            if (mode === 'Compare') out.width = 2*w;
            const ctx = out.getContext('2d');
            if (mode === 'Compare') ctx.drawImage(images.after,w,0);
            if (mode === 'Difference') ctx.drawImage(difference(),0,0);
            if (mode === 'Before' || mode === 'Compare') ctx.drawImage(images.before,0,0);
            if (mode === 'Slider') {
                ctx.save(); ctx.beginPath(); ctx.rect(0,0,w*slider.value/100,out.height); ctx.clip();
                ctx.drawImage(images.before,0,0); ctx.restore();
            }
            if (show) {
                const list = areas();
                if (selected?.kind === 'region') list.push(selected);
                for (const m of list) {
                    if (mode === 'After' && isOld(m) || mode === 'Before' && !isOld(m) ||
                        mode === 'Slider' && isOld(m) !== ((m.x+m.width/2)/w*100 < +slider.value)) continue;
                    ctx.save();
                    if (mode === 'Compare' && !isOld(m)) ctx.translate(w,0);
                    outline(ctx,m);
                    ctx.restore();
                }
            }
            const link = make('a','');
            link.download = 'agctor-' + frame.step + '-' + mode.toLowerCase() + '.png';
            link.href = out.toDataURL('image/png'); link.click();
        }
    }
};
