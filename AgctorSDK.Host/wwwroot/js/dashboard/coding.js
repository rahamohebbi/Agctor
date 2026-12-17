(() => {
    'use strict';
    const el = name => document.getElementById('cc-' + name);
    const form = el('form');
    const live = el('live'), work = live.closest('.cc-work');
    const phases = {
        Vision: ['Vision', 'Reading attached images'],
        Discuss: ['Discussion', 'Reading project context'],
        Ignore: ['Reviewer', 'Closing proposal'],
        Revert: ['Coder', 'Restoring original files'],
        Index: ['Indexer', 'Mapping the project'],
        Plan: ['Planner', 'Planning the changes'],
        Code: ['Coder', 'Drafting changes'],
        CheckDraft: ['Reviewer', 'Checking the draft in isolation'],
        Critique: ['Reviewer', 'Reviewing source and draft excerpts'],
        Inspect: ['Reviewer', 'Checking the complete draft'],
        Review: ['Reviewer', 'Processing your feedback'],
        Apply: ['Coder', 'Saving approved changes'],
        Verify: ['Tester', 'Checking saved files']
    };
    let exchange, home, timer, request, watching, viewer, graphTimer;
    let head = '', version = 0, busy = false, pinned = true;
    const make = (tag, text, cls) => {
        const node = document.createElement(tag);
        node.textContent = text;
        if (cls) node.className = cls;
        return node;
    };
    const error = message => {
        el('error').textContent = message;
        el('error').hidden = !message;
    };
    async function api(path = '', data) {
        const response = await fetch('/api/coding' + path, {
            method: data ? 'POST' : 'GET',
            headers: { 'Content-Type': 'application/json', 'X-Agctor-Coding': '1' },
            body: data ? JSON.stringify(data) : undefined
        });
        const result = await response.json().catch(() => ({}));
        if (response.status === 404 && path.endsWith('/retry'))
            throw new Error('Retry unavailable. Restart the AGCTOR host and reopen this chat.');
        if (!response.ok) throw new Error(result.error || result.title || 'Request failed (' + response.status + ')');
        return result;
    }
    el('motion').onclick = () => {
        const paused = work.classList.toggle('cc-paused');
        const label = paused ? 'Resume animation' : 'Pause animation';
        el('motion').title = label;
        el('motion').setAttribute('aria-label', label);
    };
    const clock = seconds => Math.floor(seconds / 60) + ':' + String(seconds % 60).padStart(2, '0');
    function taskLabel(run) {
        const s = run.state, projects = s.input.projects || [s.input.project];
        const files = s.plan?.files || [], index = s.changes.length;
        const excerpts = s.sources?.length || s.context?.hits?.length;
        switch (run.phase) {
            case 'Vision': return s.photoCount === 1 ? 'Inspecting your image' : 'Inspecting ' + s.photoCount + ' images';
            case 'Index': return 'Searching ' + (projects.length > 1 ? projects.length + ' projects' : projects[0]);
            case 'Discuss':
                if (excerpts) return 'Reviewing ' + excerpts + (excerpts === 1 ? ' excerpt' : ' excerpts') +
                    (s.vision ? ' and the Vision report' : '');
                return s.vision ? 'Reviewing the Vision report' : 'Preparing a response';
            case 'Code':
                if (files[index]) return ({ create: 'Creating ', delete: 'Preparing deletion of ', edit: 'Editing ' }[files[index].operation] ||
                    'Drafting ') + files[index].path + ' (' + (index + 1) + '/' + files.length + ')';
                break;
            case 'CheckDraft':
            case 'Verify':
                if (run.reply?.choice === 'test') return 'Running ' + s.test;
                if (!run.reply) return 'Checking available tests';
                break;
        }
        return phases[run.phase]?.[1] || 'Working';
    }

    // Pair actual Tech Lead dispatches and replies. Model transport and lease events are not separate work steps.
    function summarize(events, terminal) {
        const pending = new Map(), steps = [];
        let calls = 0, handoffs = 0;
        for (const event of events) {
            const r = event.route;
            if (!r) continue;
            if (r.toKind === 'llm' && r.outcome === 'started') calls++;
            if (r.from === 'Tech Lead' && r.outcome === 'started') {
                handoffs++;
                pending.set(r.exchangeId, event);
                continue;
            }
            const start = pending.get(r.exchangeId);
            if (!start || r.to !== 'Tech Lead') continue;
            pending.delete(r.exchangeId);
            const ms = Math.max(0, Date.parse(event.at) - Date.parse(start.at)) || 0;
            const retry = event.message.startsWith('Correcting ');
            const failed = r.outcome === 'failed';
            const role = start.route.operation || r.from;
            const previous = steps.at(-1);
            if (role === 'Code' && !failed && !retry && previous?.files) {
                previous.ms += ms;
                previous.text = 'Drafted ' + (++previous.files) + ' files for review.';
                continue;
            }
            const text = retry ? 'Requested a correction.' : failed ? 'Could not complete this step.' :
                event.message.length > 200 ? event.message.slice(0, 197) + '…' : event.message;
            steps.push({ role, text, ms, failed, files: role === 'Code' && !retry && !failed ? 1 : 0 });
        }
        if (terminal && pending.size) {
            const last = Array.from(pending.values()).at(-1);
            steps.push({ role: last.route.to, text: 'Stopped before reporting back.' });
        }
        return { steps, calls, handoffs };
    }
    async function loadActivity(run, box) {
        if (box.childElementCount) return;
        box.append(make('span', 'Loading activity…'));
        try {
            const events = [];
            let cursor = 0;
            while (true) {
                const page = await api('/runs/' + run.id + '/graph?after=' + cursor);
                if (!box.isConnected) return;
                events.push(...page.events);
                if (page.events.length < 200 || page.events.at(-1).sequence <= cursor) break;
                cursor = page.events.at(-1).sequence;
            }
            const { steps, calls, handoffs } = summarize(events, run.isTerminal);
            const total = steps.reduce((ms, step) => ms + (step.ms || 0), 0);
            const stats = [handoffs ? handoffs + (handoffs === 1 ? ' handoff' : ' handoffs') : '',
                calls ? calls + (calls === 1 ? ' model call' : ' model calls') : '',
                total ? clock(Math.ceil(total / 1000)) + ' active' : ''].filter(Boolean);
            const list = make('ol', '', 'cc-trace');
            for (const step of steps) {
                const row = make('li', '', step.failed ? 'cc-danger' : '');
                const label = phases[step.role]?.[0] || step.role;
                const time = step.ms == null ? '' : step.ms < 1000 ? '<1s' : clock(Math.round(step.ms / 1000));
                row.append(make('b', label), make('span', step.text), make('time', time));
                list.append(row);
            }
            box.replaceChildren(make('div', ['Tech Lead', ...stats].join(' · '), 'cc-trace-meta'), list);
            if (!steps.length && run.isTerminal) list.append(make('li', 'No completed handoffs recorded.'));
        } catch {
            const retry = button('Retry', () => { box.replaceChildren(); loadActivity(run, box); });
            box.replaceChildren(make('span', 'Activity unavailable. '), retry);
        }
    }
    function addActivity(run, item, header) {
        const panel = make('section', '', 'cc-activity-panel');
        panel.id = 'cc-activity-' + run.id;
        panel.setAttribute('aria-label', 'Agent interactions');
        const trace = make('div', '', 'cc-trace-body');
        panel.append(trace);
        const toggle = button('', () => show(panel.hidden));
        toggle.className = 'cc-activity';
        toggle.setAttribute('aria-controls', panel.id);
        toggle.title = 'Show agent interactions';
        const glyph = make('span', '', 'cc-signal-bars');
        glyph.setAttribute('aria-hidden', 'true');
        glyph.append(make('i'), make('i'), make('i'));
        const label = make('span', run.status === 'waiting' ? 'Awaiting you' :
            run.isTerminal ? 'Activity' : 'Queued', 'cc-activity-label');
        label.setAttribute('aria-live', 'polite');
        toggle.append(glyph, label, make('time', '', 'cc-activity-time'));
        function show(open) {
            panel.hidden = !open;
            toggle.setAttribute('aria-expanded', String(open));
            if (open) loadActivity(run, trace);
        }
        panel.onkeydown = event => {
            if (event.key === 'Escape') { show(false); toggle.focus(); }
        };
        show(false);
        header.insertBefore(toggle, header.lastChild);
        item.append(panel);
        return panel;
    }

    let ticker;
    function activity(run) {
        // Claims and renewals can change independently of the saved workflow revision.
        const call = run && ['queued', 'running'].includes(run.status) &&
            run.activeCalls?.find(c => c.operation === run.phase);
        const item = run && el('turn-' + run.id);
        const toggle = item?.querySelector('.cc-activity');
        live.hidden = !call;
        if (!call || !toggle) {
            clearInterval(ticker);
            exchange = null;
            if (live.parentNode !== el('progress')) el('progress').prepend(live);
            if (toggle && !run.isTerminal && run.status !== 'waiting') {
                toggle.classList.remove('is-live');
                toggle.title = 'Show agent interactions';
                toggle.querySelector('time').textContent = '';
                toggle.querySelector('.cc-activity-label').textContent = run.state.attempts ? 'Retrying' : 'Queued';
            }
            return;
        }
        if (exchange === call.exchangeId && item.contains(live)) return;
        clearInterval(ticker);
        exchange = call.exchangeId;
        item.querySelector('.cc-activity-panel').prepend(live);
        live.dataset.phase = run.phase;
        const s = run.state, files = s.plan?.files || [], index = s.changes.length;
        const agent = call.to === 'File Editor' ? call.to : phases[run.phase]?.[0] || run.phase;
        const action = taskLabel(run);
        const coding = run.phase === 'Code' && files[index];
        const title = agent + (s.attempts ? ' · Retry ' + s.attempts : '') + ' · ' + action;
        toggle.classList.add('is-live');
        toggle.title = title;
        toggle.querySelector('.cc-activity-label').textContent = title;
        el('agent').textContent = agent;
        el('action').textContent = action;
        el('detail').textContent = run.phase === 'Vision' ? s.photoCount +
            (s.photoCount === 1 ? ' image' : ' images') + ' · ' + s.input.model : s.input.model;
        el('files').replaceChildren(...(coding ? files.map((_, i) =>
            make('i', '', i < index ? 'drafted' : i === index ? 'drafting' : '')) : []));
        const elapsed = toggle.querySelector('time');
        const tick = () => {
            const seconds = Math.max(0, Math.floor((Date.now() - Date.parse(call.startedAt)) / 1000));
            elapsed.textContent = el('elapsed').textContent = clock(seconds);
        };
        tick();
        ticker = setInterval(tick, 1000);
    }
    const feed = el('feed'), goal = el('goal'), project = el('project'), mode = el('mode');
    // A running host can serve updated static scripts before it reloads the compiled Razor page.
    const photos = window.createCodingPhotos?.({ el, api, button, make, error, controls });
    if (!photos) {
        form.querySelector('#cc-add-photo')?.setAttribute('disabled', '');
        form.after(make('p', 'Restart AGCTOR and refresh this page to enable photo attachments.', 'cc-hint'));
    }
    let selection = { projects: [], create: false }, draftId = '';
    const drafts = new Map();
    const chosen = () => selection.projects[0];
    const contextMeter = window.createCodingContext?.({ el, goal, mode, getHome: () => home,
        getProjects: () => selection.projects, photoCount: () => photos?.count || 0 });
    const projectList = make('div', '', 'cc-project-list');
    projectList.setAttribute('role', 'group');
    projectList.setAttribute('aria-label', 'Projects in this chat');
    project.before(projectList);
    project.setAttribute('aria-label', 'Add project to this chat');
    const newFolder = make('div', '', 'cc-new-folder');
    project.after(newFolder);
    const folder = el('name');
    newFolder.append(folder, button('Add', addFolder, true), button('Cancel', () => showProjects(selection)));
    newFolder.hidden = true;
    folder.hidden = false;
    folder.onkeydown = e => {
        if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); addFolder(); }
        if (e.key === 'Escape') { showProjects(selection); project.focus(); }
    };
    function button(label, click, primary = false) {
        const b = make('button', label, primary ? 'cc-btn cc-primary' : 'cc-btn');
        b.type = 'button';
        b.onclick = click;
        return b;
    }
    function controls() {
        const editor = el('messages').querySelector('.cc-edit-message');
        const locked = busy || !!watching || !!editor;
        el('send').disabled = locked || !home || photos?.ready() === false;
        el('stop').hidden = !watching || ['Apply', 'Revert'].includes(watching.phase);
        el('stop').disabled = busy;
        el('graph').disabled = !head && !home?.team?.length;
        contextMeter?.refresh();
        project.disabled = busy || !!editor || !home;
        folder.disabled = busy;
        for (const b of newFolder.querySelectorAll('button')) b.disabled = busy;
        for (const b of projectList.querySelectorAll('button')) b.disabled = locked;
        for (const b of el('messages').querySelectorAll('.cc-message-tools button')) b.disabled = locked;
        if (editor) for (const field of editor.elements) field.disabled = busy;
        el('new').disabled = busy || !home;
        for (const b of el('messages').querySelectorAll('[data-test-draft]')) {
            b.hidden = b.dataset.testDraft !== head;
            b.disabled = locked;
        }
        el('messages').querySelectorAll('.cc-decision').forEach(b => {
            b.disabled = busy || !!editor || !!watching && b.dataset.run !== watching.id;
        });
    }
    const bottom = () => { if (pinned) feed.scrollTop = feed.scrollHeight; };
    feed.onscroll = () => { pinned = feed.scrollHeight - feed.scrollTop - feed.clientHeight < 60; };
    if (window.ResizeObserver) new ResizeObserver(bottom).observe(el('messages'));

    function labelModel() {
        const choice = window.ollamaPicker.selection();
        const server = document.getElementById('op-server').selectedOptions[0]?.textContent || '';
        el('model').textContent = choice ? choice.model + ' · ' + server + ' ▾' : 'Choose model ▾';
        el('model').title = el('model').textContent;
        if (photos?.count) photos.refresh();
    }
    new MutationObserver(labelModel).observe(document.getElementById('ollama-picker'), { childList: true, subtree: true });
    const picker = el('model-dialog');
    picker.addEventListener('change', labelModel);
    picker.onclose = labelModel;
    el('model').onclick = () => picker.showModal();
    el('done').onclick = () => picker.close();
    el('menu').onclick = () => {
        const open = el('sidebar').classList.toggle('cc-open');
        el('menu').setAttribute('aria-expanded', String(open));
    };

    // The graph is a projection of the selected run, including its recorded message routes.
    const dialog = el('graph-dialog');
    dialog.onclose = () => {
        clearTimeout(graphTimer);
        viewer?.destroy();
        viewer = null;
    };
    el('close').onclick = () => dialog.close();
    el('graph').onclick = () => openGraph(watching?.id || head);
    function openGraph(id) {
        const run = home.runs.find(r => r.id === id);
        el('graph-goal').textContent = run?.input.goal || (id ? chosen() : 'Start a conversation to see live handoffs.');
        el('events').replaceChildren();
        dialog.showModal();
        const graph = viewer = window.AgctorAgentRunGraph.create(el('viewer'), {
            layoutKey: 'coding/' + (id || 'new'), team: home.team
        });
        if (!id) return;
        let cursor = 0;
        async function draw() {
            try {
                const snapshot = await api('/runs/' + id + '/graph?after=' + cursor);
                if (viewer !== graph) return;
                graph.setData(snapshot.graph, snapshot.events, { replaceEvents: !cursor });
                for (const event of snapshot.events) {
                    cursor = event.sequence;
                    const r = event.route;
                    const who = r ? r.from + ' → ' + r.to : event.agent;
                    const entry = make('li', '');
                    entry.append(make('strong', who), make('span', event.message));
                    el('events').prepend(entry);
                }
                if (snapshot.terminal && snapshot.events.length < 200) return;
            } catch (e) {
                if (graph !== viewer) return;
                el('graph-goal').textContent = e.message;
            }
            graphTimer = setTimeout(draw, 2000);
        }
        draw();
    }
    function markdown(message) {
        const body = make('div', '', 'cc-answer');
        const raw = window.AgctorDiagrams.markdown(message);
        if (window.marked && window.DOMPurify) {
            body.innerHTML = window.DOMPurify.sanitize(window.marked.parse(raw), {
                ALLOWED_TAGS: ['p','strong','em','del','ul','ol','li','pre','code','blockquote','h1','h2','h3','h4',
                    'br','hr','table','thead','tbody','tr','td','th','a'],
                ALLOWED_ATTR: ['class', 'href'], ALLOW_DATA_ATTR: false
            });
            body.querySelectorAll('a').forEach(a => {
                if (!/^https?:\/\//i.test(a.getAttribute('href') || '')) a.removeAttribute('href');
                a.rel = 'noreferrer noopener'; a.target = '_blank';
            });
            body.querySelectorAll('[class]').forEach(n => {
                if (n.tagName !== 'CODE' || !/^language-[\w-]+$/.test(n.className)) n.removeAttribute('class');
            });
        } else body.textContent = raw;
        return body;
    }
    async function retryMessage(run, text) {
        if (busy || watching) return;
        if (run.state.disposition === 'proposed' &&
            !confirm('Replace this unmerged proposal with a new response? Your files will stay unchanged.')) return;
        busy = true;
        error('');
        controls();
        try {
            const result = await api('/runs/' + run.id + '/retry', { revision: run.revision, goal: text });
            const queued = result.run;
            const row = home.runs.find(r => r.id === run.id);
            if (row) Object.assign(row, { input: queued.state.input, status: queued.status });
            // Keep the chat head, later turns, and any unsent composer draft in place.
            pinned = run.id === head;
            render(queued);
            history();
            if (pinned) bottom();
            else el('turn-' + run.id).querySelector('.cc-byline').scrollIntoView?.({ block: 'nearest' });
            watch(queued);
        } catch (e) { error(e.message); }
        finally { busy = false; controls(); }
    }
    function messageTools(run, row) {
        const tools = make('div', '', 'cc-message-tools');
        function action(label, path, click) {
            const b = button('', click);
            b.title = label;
            b.setAttribute('aria-label', label);
            const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
            svg.setAttribute('viewBox', '0 0 24 24');
            svg.setAttribute('aria-hidden', 'true');
            const line = document.createElementNS(svg.namespaceURI, 'path');
            line.setAttribute('d', path);
            svg.append(line);
            b.append(svg);
            tools.append(b);
            return b;
        }
        const edit = action('Edit message', 'M15 5l4 4M4 20l5-1L21 7a2 2 0 0 0 0-3l-1-1a2 2 0 0 0-3 0L5 15Z', () => {
            const editor = make('form', '', 'cc-edit-message');
            const field = make('textarea', '');
            field.value = run.state.input.goal;
            field.maxLength = 4000;
            field.required = true;
            field.setAttribute('aria-label', 'Edit message');
            const cancel = button('Cancel', () => {
                editor.remove();
                row.hidden = false;
                error('');
                controls();
                edit.focus();
            });
            const submit = make('button', 'Save & retry', 'cc-btn cc-primary');
            submit.type = 'submit';
            const actions = make('div', '', 'cc-actions');
            if (run.state.photoCount) actions.append(make('small', 'Original photos included'));
            actions.append(cancel, submit);
            editor.append(field, actions);
            editor.onsubmit = e => {
                e.preventDefault();
                if (!field.value.trim()) return field.focus();
                retryMessage(run, field.value.trim());
            };
            field.onkeydown = e => {
                if (e.isComposing) return;
                if (e.key === 'Escape') cancel.click();
                if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); editor.requestSubmit(); }
            };
            field.oninput = () => {
                field.style.height = 'auto';
                field.style.height = field.scrollHeight + 'px';
            };
            row.hidden = true;
            row.after(editor);
            controls();
            field.oninput();
            field.focus();
            field.setSelectionRange(field.value.length, field.value.length);
        });
        const retry = action('Retry message', 'M3 4v6h6M3 10a9 9 0 1 1 1 7', () => retryMessage(run));
        if (run.status === 'failed') retry.append('Retry');
        row.prepend(tools);
    }
    function fileDiff(file) {
        const panel = make('details', '');
        const action = file.delete ? 'Delete ' : file.hash ? 'Edit ' : 'Create ';
        panel.append(make('summary', action + file.path + ' · ' + file.check, file.delete ? 'cc-danger' : ''));
        for (const edit of file.edits) {
            if (edit.search) panel.append(make('pre', edit.search.split('\n').map(l => '− ' + l).join('\n'), 'remove'));
            if (edit.replace) panel.append(make('pre', edit.replace.split('\n').map(l => '+ ' + l).join('\n'), 'add'));
        }
        return panel;
    }
    function fileProgress(run) {
        const box = make('details', '', 'cc-file-progress');
        box.open = true;
        const changes = run.state.changes;
        const total = run.state.plan?.files.length || changes.length;
        const title = run.phase === 'Code' ? 'Drafts · ' + changes.length + ' of ' + total + ' ready' :
            run.phase === 'Apply' ? 'Saving files' : 'Restoring files';
        box.append(make('summary', title));
        if (run.phase === 'Code') changes.forEach(file => box.append(fileDiff(file)));
        const current = make('div', '', 'cc-writing');
        const code = make('pre', '');
        code.hidden = true;
        current.append(make('span', taskLabel(run)), code);
        box.append(current);
        return box;
    }
    // The durable run poll remains authoritative. Disconnecting a tab only stops its preview.
    let stream;
    async function streamFile(run) {
        const target = run && el('turn-' + run.id)?.querySelector('.cc-writing');
        if (target && stream?.target === target) return;
        stream?.controller.abort();
        stream = null;
        if (!target) return;
        const controller = new AbortController();
        stream = { target, controller };
        try {
            const response = await fetch('/api/coding/runs/' + run.id + '/files?revision=' + run.revision,
                { headers: { 'X-Agctor-Coding': '1' }, signal: controller.signal });
            if (!response.ok || !response.body) return;
            const reader = response.body.getReader(), decoder = new TextDecoder();
            const code = target.querySelector('pre');
            let pending = '';
            while (target.isConnected && !controller.signal.aborted) {
                const { value, done } = await reader.read();
                if (done || !target.isConnected || controller.signal.aborted) break;
                const lines = (pending + decoder.decode(value, { stream: true })).split('\n');
                pending = lines.pop();
                for (const line of lines) {
                    if (!line.trim()) continue;
                    const frame = JSON.parse(line);
                    const action = { apply: 'Saved', revert: 'Restored', create: 'Creating', edit: 'Editing' }[frame.operation];
                    if (frame.path) target.firstChild.textContent = action + ' · ' + frame.path;
                    if (!frame.text) continue;
                    const follow = code.hidden || code.scrollHeight - code.scrollTop - code.clientHeight < 24;
                    code.hidden = false;
                    code.className = frame.field === 'search' ? 'remove' : 'add';
                    const sign = frame.field === 'search' ? '− ' : '+ ';
                    code.textContent = sign + frame.text.replaceAll('\n', '\n' + sign);
                    if (follow) code.scrollTop = code.scrollHeight;
                }
            }
        } catch { /* The next poll reconnects, or shows the completed diff. */ }
        finally {
            controller.abort();
            if (stream?.controller === controller) stream = null;
        }
    }
    function message(run) {
        const s = run.state;
        const item = make('article', '', 'cc-turn');
        item.id = 'cc-turn-' + run.id;
        item.dataset.revision = run.revision;
        const header = make('div', '', 'cc-byline');
        header.append(make('strong', 'AGCTOR'), make('span', [s.input.model, s.server?.name].filter(Boolean).join(' · '), 'cc-model-name'),
            button('Graph', () => openGraph(run.id)));
        const user = make('div', s.input.goal, 'cc-user');
        if (s.photoCount && photos) user.append(photos.history(run.id, s.photoCount));
        const row = make('div', '', 'cc-prompt-row');
        row.append(user);
        if (run.isTerminal && !s.applied && s.disposition !== 'merged') messageTools(run, row);
        item.append(row, header);
        const scope = s.input.projects || [s.input.project];
        const info = make('span', scope.join(' · '), 'cc-turn-projects');
        info.title = 'Projects for this message: ' + scope.join(', ');
        header.insertBefore(info, header.lastChild);
        const panel = addActivity(run, item, header);
        const pending = run.status === 'queued' || run.status === 'running';
        if (s.answer) item.append(markdown(s.answer));
        else if (!pending) {
            if (s.plan?.summary && s.changes.length) item.append(make('p', s.plan.summary));
            item.append(make('p', run.summary, run.status === 'failed' ? 'cc-danger' : ''));
        }
        if (s.vision?.observations) {
            const report = make('details', '', 'cc-sources cc-vision-report');
            report.append(make('summary', 'Vision report to Tech Lead'), make('p', s.vision.observations));
            panel.append(report);
        }
        if (s.review) {
            const report = make('details', '', 'cc-sources cc-review-report');
            const notes = make('ul', '');
            for (const note of s.review.notes) notes.append(make('li', note));
            report.append(make('summary', 'Reviewer · ' + s.review.summary), notes);
            panel.append(report);
        }
        const sources = s.sources || s.context?.hits;
        if (sources?.length) {
            const details = make('details', '', 'cc-sources');
            details.append(make('summary', 'Source context · ' + sources.length + ' excerpts' + (s.limited ? ' · Partial index' : '')));
            const content = make('div', '');
            details.append(content);
            let loaded = false;
            details.ontoggle = async () => {
                if (!details.open || loaded) return;
                loaded = true;
                content.textContent = 'Loading excerpts…';
                try {
                    const { run: full } = await api('/runs/' + run.id);
                    const ctx = full.state.context;
                    content.replaceChildren(make('p', ctx.files + ' files · ' + ctx.links + ' links · ' + ctx.vectors + ' sparse vectors'));
                    for (const hit of ctx.hits) {
                        const part = make('details', '');
                        part.append(make('summary', hit.path + ' · line ' + hit.line), make('pre', hit.excerpt));
                        if (hit.related.length) part.append(make('p', 'Related files · ' + hit.related.join(', ')));
                        content.append(part);
                    }
                } catch (e) { content.textContent = e.message; loaded = false; }
            };
            panel.append(details);
        }
        if (s.limited && !sources?.length) panel.append(make('p', 'Partial index. Some project files were omitted.'));
        if (pending) {
            if (['Code', 'Apply', 'Revert'].includes(run.phase)) item.append(fileProgress(run));
            return item;
        }
        if (s.sandbox) {
            const env = s.sandbox;
            item.append(make('p', env.provider + ' · ' + env.image + ' · ' + env.fileCount + ' files · Offline', 'cc-sources'));
        }
        if (run.status === 'failed' && /sandbox/i.test(run.summary)) {
            const link = make('a', 'Sandbox settings', 'cc-btn');
            link.href = '/Dashboard#sandbox';
            item.append(link);
        }
        if (s.test) item.append(make('pre', s.test, 'cc-command'));
        if (s.output) item.append(make('pre', s.output));
        if (s.changes.length) {
            const patch = make('section', '', 'cc-patch');
            patch.append(make('strong', s.changes.length + (s.changes.length === 1 ? ' file' : ' files') +
                ' · ' + (s.disposition || (s.applied ? 'merged' : 'draft'))));
            s.changes.forEach(file => patch.append(fileDiff(file)));
            item.append(patch);
        }
        const actions = make('div', '', 'cc-actions');
        function decide(label, action, data, primary) {
            const b = button(label, () => {
                if (['merge', 'apply'].includes(data.choice)) {
                    const deleted = s.changes.filter(file => file.delete).map(file => file.path);
                    if (deleted.length && !confirm('Apply these changes and delete the following files?\n\n' + deleted.join('\n'))) return;
                }
                if (data.choice === 'revert' && !confirm('Restore the original files and remove files created by this change?')) return;
                if (data.choice === 'revise') {
                    if (photos?.count) return error('Send photos in a new message after closing this review.');
                    data.text = goal.value.trim();
                    if (!data.text) return error('Type your revision in the message box first.');
                }
                submitAction(run.id, action, { ...data, revision: run.revision });
            }, primary);
            b.classList.add('cc-decision');
            b.dataset.run = run.id;
            actions.append(b);
        }
        if (run.status === 'waiting') {
            item.append(make('p', run.question.prompt));
            for (const [i, c] of run.question.choices.entries()) {
                decide(c.label, 'reply', { questionId: run.question.id, choice: c.id }, !i);
            }
            decide('Cancel', 'cancel', {});
        }
        if (run.status === 'completed' && s.disposition === 'proposed') {
            decide(scope.length > 1 ? 'Merge changes' : 'Merge into project', 'changes', { choice: 'merge' }, true);
            if (run.id === head && scope.length === 1) {
                const test = button('Test draft', () => {
                    if (run.id !== head) return error('Choose the latest unmerged draft.');
                    if (goal.value.trim() || photos?.count) return error('Finish your current message before testing this draft.');
                    prompt('Test this draft before merging.', 'draft');
                });
                test.dataset.testDraft = run.id;
                actions.append(test);
            }
            decide('Ignore', 'changes', { choice: 'ignore' });
        }
        if (run.status === 'completed' && s.disposition === 'merged') {
            decide('Revert', 'changes', { choice: 'revert' });
            if (run.id === head) actions.append(button('Run unit tests', () => prompt('Run the unit tests.', 'unit')),
                button('Run integration tests', () => prompt('Run integration tests.', 'integration')));
        }
        if (actions.childElementCount) item.append(actions);
        return item;
    }
    function render(run) {
        const prev = el('turn-' + run.id);
        if (prev?.dataset.revision === String(run.revision)) return;
        contextMeter?.record(run);
        const node = message(run);
        if (prev) {
            const preview = node.querySelector('.cc-file-progress');
            if (preview && prev.querySelector('.cc-file-progress:not([open])')) preview.open = false;
            const opened = new Set([...prev.querySelectorAll(':is(.cc-patch,.cc-file-progress) details[open]')].map(d => d.firstChild.textContent));
            for (const d of node.querySelectorAll(':is(.cc-patch,.cc-file-progress) details')) d.open = opened.has(d.firstChild.textContent);
            const report = node.querySelector('.cc-vision-report');
            if (report && prev.querySelector('.cc-vision-report[open]')) report.open = true;
            const expanded = prev.querySelector('.cc-activity[aria-expanded="true"]');
            const focused = prev.querySelector('.cc-activity') === document.activeElement;
            prev.replaceWith(node);
            const toggle = node.querySelector('.cc-activity');
            if (expanded && !run.isTerminal) toggle.click();
            if (focused) toggle.focus({ preventScroll: true });
        }
        else el('messages').append(node);
        window.AgctorDiagrams.enhance(node);
    }
    function selectionFor(run) {
        return run.selection || { projects: run.input.projects || [run.input.project],
            create: run.input.create && !home.projects.includes(run.input.project) };
    }
    function showProjects(next) {
        selection = next;
        const { projects, create } = next;
        newFolder.hidden = true;
        folder.value = '';
        project.replaceChildren(new Option(projects.length ? '＋ Add project' : 'Choose a project', ''),
            ...(create ? [] : [new Option('＋ New project', ':new')]),
            ...home.projects.filter(name => !projects.includes(name)).map(name => new Option(name, name)));
        projectList.hidden = projects.length === 0;
        projectList.replaceChildren();
        for (const [index, name] of projects.entries()) {
            const isNew = index === 0 && create;
            const missing = !isNew && !home.projects.includes(name);
            const chip = make('div', '', 'cc-project-chip');
            const label = button(name, () => {
                if (index === 0) return;
                if (create) return error('Finish creating the new project or remove it before changing the test target.');
                saveProjects({ projects: [name, ...projects.filter(p => p !== name)], create: false });
            });
            label.className = 'cc-project-label';
            label.title = index ? 'Set ' + name + ' as the test target' : name + ' · Test target';
            label.setAttribute('aria-pressed', String(index === 0));
            const remove = button('×', () => saveProjects({
                projects: projects.filter(p => p !== name), create: create && index !== 0
            }));
            remove.className = 'cc-project-remove';
            remove.title = 'Remove ' + name + ' from this chat';
            remove.setAttribute('aria-label', remove.title);
            chip.append(label);
            if (missing || isNew || (index === 0 && projects.length > 1)) {
                chip.append(make('small', missing ? 'Missing' : isNew ? 'New' : 'Tests'));
            }
            chip.append(remove);
            projectList.append(chip);
        }
        controls();
    }
    function storeDraft(value) {
        try {
            if (value?.projects.length) {
                drafts.set(draftId, value);
                localStorage.setItem(draftId, JSON.stringify({ root: home.root, selection: value }));
            } else {
                drafts.delete(draftId);
                localStorage.removeItem(draftId);
            }
        } catch { error('Browser storage unavailable. Draft projects will last only in this tab.'); }
    }
    function openDraft(id = 'agctor-chat-draft:' + crypto.randomUUID(), keepDraft = false) {
        draftId = id;
        reset('', keepDraft);
        showProjects(drafts.get(id) || { projects: [], create: false });
    }
    async function saveProjects(next) {
        project.value = '';
        if (busy) return false;
        if (watching) { error('Finish or stop the current message before changing its projects.'); return false; }
        error('');
        if (head) {
            const run = home.runs.find(r => r.id === head);
            busy = true;
            controls();
            try {
                next = await api('/runs/' + head + '/projects', next);
                if (run) for (const other of home.runs) if (other.threadId === run.threadId) other.selection = next;
            } catch (e) {
                error(e.message);
                return false;
            } finally { busy = false; controls(); }
        } else storeDraft(next);
        showProjects(next);
        history();
        goal.focus();
        return true;
    }
    async function addFolder() {
        const name = folder.value.trim();
        if (!name || /[\\/:*?"<>|]/.test(name) || name.startsWith('.') || name.endsWith('.')) {
            error('Enter a new folder name, without a path.');
            folder.focus();
            return false;
        }
        if (home.projects.includes(name) || selection.projects.includes(name)) {
            error('That project already exists. Select it from the list.');
            return false;
        }
        return saveProjects({ projects: [name, ...selection.projects], create: true });
    }
    function history() {
        const seen = new Set();
        const rows = [];
        for (const [id, draft] of drafts) {
            const row = button('', () => { if (!busy) openDraft(id); });
            row.append(make('strong', 'New chat'), make('small', draft.projects.join(', ') + ' · Draft'));
            if (!head && id === draftId) row.setAttribute('aria-current', 'page');
            rows.push(row);
        }
        for (const r of home.runs) {
            if (seen.has(r.threadId)) continue;
            seen.add(r.threadId);
            const row = button('', () => { if (!busy) open(r); });
            const first = home.runs.find(t => t.id === r.threadId) || r;
            const names = selectionFor(r).projects.join(', ') || 'No projects';
            row.append(make('strong', first.input.goal), make('small', names + ' · ' + r.status));
            row.title = first.input.goal;
            if (head === r.id) row.setAttribute('aria-current', 'page');
            rows.push(row);
        }
        el('history').replaceChildren(...(rows.length ? rows : [make('p', 'Your chats will appear here.')]));
        el('root').textContent = home.root;
        el('root').title = home.root;
    }
    function reset(id, keepDraft = false) {
        version++;
        clearTimeout(timer);
        watching = null;
        streamFile();
        contextMeter?.reset();
        activity();
        el('status').textContent = '';
        error('');
        head = id;
        if (!keepDraft) {
            mode.value = 'auto';
            goal.value = '';
            goal.style.height = '';
            photos?.remove();
        }
        pinned = true;
        el('messages').replaceChildren();
        el('idle').hidden = !!id;
        el('sidebar').classList.remove('cc-open');
        el('menu').setAttribute('aria-expanded', 'false');
        rememberChat(id || draftId);
        history();
        controls();
    }
    async function open(r, keepDraft = false) {
        reset(r.id, keepDraft);
        const v = version;
        const name = r.input.project;
        showProjects(selectionFor(r));
        busy = true;
        controls();
        let active;
        try {
            const turns = await api('/runs/' + r.id + '/conversation?project=' + encodeURIComponent(name));
            if (version !== v) return;
            turns.forEach(render);
            bottom();
            active = turns.find(t => !t.isTerminal);
        } catch (e) { if (v === version) error(e.message); }
        finally { if (v === version) { busy = false; controls(); } }
        // Starting a poll advances version. Release the history load's lock first.
        if (active && v === version) watch(active);
    }
    function watch(run) {
        clearTimeout(timer);
        watching = run;
        controls();
        poll(run.id, ++version);
    }
    async function poll(id, v) {
        try {
            const response = await api('/runs/' + id + '?compact=true&revision=' + (watching.revision ?? -1));
            if (v !== version) return;
            const run = response.run || { ...watching, activeCalls: response.activeCalls };
            watching = run;
            render(run);
            activity(run);
            streamFile(run);
            el('status').textContent = run.status !== 'waiting' ? '' :
                run.phase === 'Review' ? 'Choose a review action above. Cancel keeps your message and leaves the files unchanged.' :
                'Choose an action above to continue. You can type your next message now.';
            bottom();
            if (run.isTerminal) {
                activity();
                const data = await api();
                if (v !== version) return;
                home = data;
                watching = null;
                const latest = home.runs.find(r => r.id === head);
                if (latest) showProjects(selectionFor(latest));
                history();
                controls();
                return;
            }
            controls();
        } catch (e) {
            if (v !== version) return;
            activity();
            const stale = el('turn-' + id)?.querySelector('.cc-activity.is-live');
            if (stale) {
                stale.classList.remove('is-live');
                stale.querySelector('time').textContent = '';
                stale.querySelector('.cc-activity-label').textContent = 'Reconnecting';
                stale.title = 'Show agent interactions';
            }
            el('status').textContent = 'Reconnecting… ' + e.message;
        }
        if (v === version) timer = setTimeout(() => poll(id, v), watching.status === 'waiting' ? 8000 : 1600);
    }
    async function submitAction(id, action, data) {
        if (busy) return;
        const v = ++version;
        streamFile();
        busy = true;
        clearTimeout(timer);
        error('');
        controls();
        try {
            await api('/runs/' + id + '/' + action, data);
            if (data.choice === 'revise' && goal.value.trim() === data.text) goal.value = '';
        } catch (e) { error(e.message); }
        finally {
            busy = false;
            if (version === v) watch({ id, phase: action === 'changes' ? 'Apply' : '' });
        }
    }
    function prompt(text, type = 'auto') {
        mode.value = type;
        photos?.refresh();
        goal.value = text;
        contextMeter?.refresh();
        goal.focus();
    }
    el('stop').onclick = () => submitAction(watching.id, 'cancel', {});
    el('new').onclick = () => { openDraft(); goal.focus(); };
    project.onchange = () => {
        const name = project.value;
        if (!name) { showProjects(selection); return; }
        if (watching || (!home.chatProjects && (head || selection.projects.length))) {
            project.value = '';
            return error(watching ? 'Finish or stop the current message before changing its projects.' :
                'Restart AGCTOR and refresh this page to enable multiple projects in a chat.');
        }
        if (name === ':new') {
            newFolder.hidden = false;
            folder.focus();
        } else saveProjects({ ...selection, projects: [...selection.projects, name] });
    };
    el('idle').querySelectorAll('[data-prompt]').forEach(b => b.onclick = () =>
        prompt(b.dataset.prompt, b.dataset.prompt.startsWith('Run') ? 'unit' : 'ask'));
    goal.oninput = () => {
        goal.style.height = 'auto';
        goal.style.height = Math.min(180, goal.scrollHeight) + 'px';
    };
    goal.onkeydown = e => {
        if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) {
            e.preventDefault();
            if (!el('send').disabled) form.requestSubmit();
        }
    };
    form.onsubmit = async e => {
        e.preventDefault();
        if (busy || watching || el('messages').querySelector('.cc-edit-message') || (!goal.value.trim() && !photos?.count)) return;
        if (photos && !photos.ready()) { photos.refresh(); return; }
        const model = window.ollamaPicker.selection();
        if (!model) { picker.showModal(); return; }
        if (!newFolder.hidden && !await addFolder()) return;
        const name = chosen();
        if (!name) { project.focus(); return error('Add a project to this chat before sending.'); }
        const draft = goal.value;
        const attached = photos?.snapshot() || [];
        const input = { project: name, projects: selection.projects, create: selection.create, mode: draft.trim() ? mode.value : 'ask',
            goal: draft.trim() || 'Explain what you see in the attached photos in the context of this project.',
            parentId: head || null, ...model };
        const key = JSON.stringify([input, attached.map(p => p.id)]);
        if (request?.key !== key) request = { key, id: crypto.randomUUID() };
        busy = true;
        error('');
        controls();
        try {
            const images = attached.length ? attached.map(p => p.url.split(',')[1]) : undefined;
            const result = await api('/runs', { ...input, images, requestId: request.id });
            request = null;
            const threadId = home.runs.find(r => r.id === head)?.threadId || result.id;
            if (!head) storeDraft(null);
            head = result.id;
            home.runs.unshift({ id: head, threadId, input, selection, status: 'queued' });
            rememberChat(head);
            if (goal.value === draft) {
                goal.value = '';
                goal.style.height = '';
                mode.value = 'auto';
            }
            photos?.remove(attached);
            pinned = true;
            el('idle').hidden = true;
            history();
            watch({ id: head });
        } catch (e) { error(e.message); }
        finally { busy = false; controls(); }
    };
    function rememberChat(id) {
        try { localStorage.setItem('agctor-coding-run', id); }
        catch { /* Server-side threads still work without browser storage. */ }
    }
    controls();
    (async () => {
        home = await api();
        let last, keys = [];
        try {
            last = localStorage.getItem('agctor-coding-run');
            keys = Object.keys(localStorage).filter(k => k.startsWith('agctor-chat-draft:'));
        } catch { /* Browser storage is optional. */ }
        for (const key of keys) {
            try {
                const saved = JSON.parse(localStorage.getItem(key));
                if (saved.root === home.root && Array.isArray(saved.selection?.projects) &&
                    saved.selection.projects.every(p => typeof p === 'string')) drafts.set(key, saved.selection);
            } catch { /* Leave an unreadable draft out of the sidebar. */ }
        }
        const r = home.runs.find(t => t.id === last);
        if (r) await open(home.runs.find(t => t.threadId === r.threadId), true);
        else openDraft(drafts.has(last) ? last : undefined, true);
        labelModel();
    })().catch(e => error(e.message));
})();
