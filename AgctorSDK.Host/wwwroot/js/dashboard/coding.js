(() => {
    'use strict';
    const el = name => document.getElementById('cc-' + name);
    const form = el('form');
    const live = el('live'), work = live.closest('.cc-work');
    const phases = {
        Index: ['Indexer', 'Mapping the project'],
        Plan: ['Planner', 'Planning the changes'],
        Code: ['Coder', 'Drafting changes'],
        Review: ['Reviewer', 'Processing your feedback'],
        Apply: ['Editor', 'Saving approved changes'],
        Verify: ['Verifier', 'Checking saved files']
    };
    let exchange, lastEvent, stale = false;
    let home, current = '', timer, version = 0, request, lastRevision = -1;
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
        if (!response.ok) throw new Error(result.error || result.title || 'Request failed (' + response.status + ')');
        return result;
    }
    function mode() {
        const create = form.elements.mode.value === 'new';
        el('create').hidden = el('name').disabled = !create;
        el('open').hidden = el('project').disabled = create;
        el('goal').placeholder = create ? 'Build a weather dashboard with a city search, a five-day forecast and tests.' :
            'Add a regression test for duplicate orders and fix the checkout logic.';
    }
    function graph(run) {
        const phase = home.stages.indexOf(run?.phase);
        el('stages').replaceChildren(...home.stages.map((stage, i) => {
            const done = run?.status === 'completed' || i < phase;
            const li = make('li', stage, done ? 'done' : i === phase ? 'active' : '');
            li.prepend(make('b', done ? '✓' : i + 1));
            if (!done && i === phase) li.setAttribute('aria-current', 'step');
            return li;
        }));
    }
    el('motion').onclick = () => {
        const paused = work.classList.toggle('cc-paused');
        const label = paused ? 'Resume animation' : 'Pause animation';
        el('motion').title = label;
        el('motion').setAttribute('aria-label', label);
    };
    function activity(run) {
        // Claims and renewals can change independently of the saved workflow revision.
        const call = run && ['queued', 'running'].includes(run.status) &&
            run.activeCalls?.find(c => c.operation === run.phase);
        live.hidden = !call;
        work.classList.toggle('cc-working', !!call);
        if (!call) {
            exchange = null;
            return;
        }
        const seconds = Math.max(0, Math.floor((Date.now() - Date.parse(call.startedAt)) / 1000));
        el('elapsed').textContent = Math.floor(seconds / 60) + ':' + String(seconds % 60).padStart(2, '0');
        if (exchange === call.exchangeId) return;
        exchange = call.exchangeId;
        live.dataset.phase = run.phase;
        const s = run.state, files = s.plan?.files || [], index = s.changes.length;
        const [agent, action] = phases[run.phase];
        const testing = run.phase === 'Verify' && run.reply?.choice === 'test';
        const coding = run.phase === 'Code' && files[index];
        el('agent').textContent = agent + (s.attempts ? ' · Retry ' + s.attempts : '');
        el('action').textContent = coding ? 'Drafting file ' + (index + 1) + ' of ' + files.length :
            testing ? 'Running tests' : action;
        el('detail').textContent = coding ? coding.path : testing ? s.test :
            run.phase === 'Plan' ? s.input.model : s.input.project;
        el('files').replaceChildren(...(coding ? files.map((_, i) =>
            make('i', '', i < index ? 'drafted' : i === index ? 'drafting' : '')) : []));
    }
    function show({ run, events }) {
        const s = run.state;
        activity(run);
        const status = !live.hidden ? 'running' : run.status;
        if (el('status').dataset.status !== status) {
            el('status').dataset.status = status;
            el('status').textContent = status === 'waiting' ? 'Needs review' : status;
        }
        const sequence = events.at(-1)?.sequence;
        if (sequence !== lastEvent) {
            lastEvent = sequence;
            el('events').replaceChildren(...events.slice().reverse().map(e => make('li',
                new Date(e.at).toLocaleTimeString() + ' · ' + e.agent + ' — ' + e.message)));
        }
        if (run.revision === lastRevision) return;
        lastRevision = run.revision;
        el('results').hidden = false;
        el('idle').hidden = true;
        el('title').textContent = s.input.project;
        el('summary').textContent = run.summary;
        el('stop').hidden = run.isTerminal || run.phase === 'Apply';
        graph(run);
        const plan = el('plan');
        plan.replaceChildren(make('h3', s.input.goal), make('p', [s.server?.name, s.input.model, s.server?.url].filter(Boolean).join(' · ')));
        if (s.plan) {
            plan.append(make('p', s.plan.summary));
            const list = make('ol', '');
            s.plan.files.forEach((f, i) => list.append(make('li', (i < s.changes.length ? '✓ ' : (i + 1) + '. ') +
                f.path + ' — ' + f.instruction)));
            plan.append(list);
        }
        const patch = el('patch');
        patch.replaceChildren();
        for (const file of s.changes) {
            const panel = make('details', '');
            panel.open = run.status === 'waiting' && !s.applied;
            panel.append(make('summary', (file.hash ? 'Edit ' : 'Create ') + file.path + ' · ' + file.check));
            for (const edit of file.edits) {
                if (edit.search) panel.append(make('pre', edit.search.split('\n').map(l => '− ' + l).join('\n'), 'remove'));
                panel.append(make('pre', edit.replace.split('\n').map(l => '+ ' + l).join('\n'), 'add'));
            }
            patch.append(panel);
        }
        el('review').hidden = run.status !== 'waiting';
        if (run.status === 'waiting') {
            el('question').textContent = run.question.prompt;
            el('feedback').hidden = !run.question.allowFreeText;
            el('feedback').value = '';
            el('choices').replaceChildren(...run.question.choices.map((choice, i) => {
                const button = make('button', choice.label, i ? '' : 'cc-primary');
                button.onclick = () => {
                    const text = el('feedback').value.trim();
                    if (choice.id === 'revise' && !text) return error('Enter revision instructions first.');
                    if (choice.id === 'apply' && text) return error('Choose Revise to send feedback, or clear it before applying.');
                    act('reply', { revision: run.revision, questionId: run.question.id, choice: choice.id, text });
                };
                return button;
            }));
        }
        el('output').hidden = !s.output;
        el('output').textContent = s.output || '';
        const ctx = s.context;
        el('map').hidden = !ctx;
        if (ctx) {
            el('map').querySelector('summary').textContent = 'Source graph · ' + ctx.files + ' files · ' + ctx.links +
                ' links · ' + ctx.vectors + ' sparse vectors';
            const hits = el('hits');
            hits.replaceChildren(make('p', (ctx.ranking || 'Sparse ranking') + ' · ' + ctx.reused + ' files reused. Links are inferred from symbols and file names.' +
                (ctx.limited ? ' Index limit reached. Results cover part of the project.' : '')));
            for (const hit of ctx.hits) {
                const details = make('details', '');
                details.append(make('summary', hit.path + ' · line ' + hit.line), make('pre', hit.excerpt));
                if (hit.related.length) details.append(make('p', 'Linked to ' + hit.related.join(' · ')));
                hits.append(details);
            }
        }
    }
    async function catalog() {
        home = await api();
        const project = el('project').value;
        el('root').textContent = home.root;
        el('project').replaceChildren(new Option('Choose a folder', ''), ...home.projects.map(p => new Option(p, p)));
        if (home.projects.includes(project)) el('project').value = project;
        el('history').replaceChildren(new Option('New task', ''), ...home.runs.map(r =>
            new Option(r.input.project + ' · ' + r.status + ' · ' + r.input.goal.slice(0, 38), r.id)));
        el('history').value = current;
    }
    async function refresh(v) {
        clearTimeout(timer);
        const id = current;
        try {
            const result = await api('/runs/' + id);
            if (v !== version) return;
            if (stale) { stale = false; error(''); }
            const changed = result.run.revision !== lastRevision;
            show(result);
            if (changed && (result.run.isTerminal || result.run.status === 'waiting')) {
                await catalog();
                if (v !== version) return;
                if (result.run.state.applied && home.projects.includes(result.run.state.input.project)) {
                    form.elements.mode.value = 'open';
                    el('project').value = result.run.state.input.project;
                    mode();
                }
                if (result.run.isTerminal) return;
            }
        } catch (e) {
            if (v !== version) return;
            stale = true;
            activity();
            if (!['completed', 'cancelled', 'failed'].includes(el('status').dataset.status)) {
                el('status').dataset.status = 'offline';
                el('status').textContent = 'Reconnecting';
            }
            error(e.message);
        }
        if (v === version) timer = setTimeout(() => refresh(v), el('review').hidden ? 1800 : 8000);
    }
    function select(id) {
        clearTimeout(timer);
        current = id;
        version++;
        error('');
        stale = false;
        lastEvent = null;
        activity();
        delete el('status').dataset.status;
        lastRevision = -1;
        el('history').value = id;
        localStorage.setItem('agctor-coding-run', id);
        el('results').hidden = el('stop').hidden = true;
        el('idle').hidden = !!id;
        el('summary').textContent = id ? 'Loading run…' : 'Describe a task to start a run.';
        el('status').textContent = id ? 'Loading' : 'Ready';
        el('title').textContent = 'Agent workflow';
        graph();
        if (id) {
            const input = home.runs.find(r => r.id === id)?.input;
            if (input) {
                form.elements.mode.value = home.projects.includes(input.project) ? 'open' : 'new';
                el('project').value = input.project;
                el('name').value = input.project;
                el('goal').value = input.goal;
                mode();
            }
            refresh(version);
        } else el('goal').value = '';
    }
    async function act(action, body) {
        const v = ++version;
        clearTimeout(timer);
        error('');
        const controls = document.querySelectorAll('#cc-review button,#cc-stop');
        controls.forEach(b => b.disabled = true);
        try { await api('/runs/' + current + '/' + action, body); }
        catch (e) { if (v === version) error(e.message); }
        finally {
            controls.forEach(b => b.disabled = false);
            if (v === version) refresh(v);
        }
    }
    el('stop').onclick = () => act('cancel', {});
    el('history').onchange = e => select(e.target.value);
    form.onchange = mode;
    form.onsubmit = async event => {
        event.preventDefault();
        const create = form.elements.mode.value === 'new';
        const selection = window.ollamaPicker.selection();
        if (!selection) return error('Select an Ollama server and model first.');
        const input = { create, project: el(create ? 'name' : 'project').value.trim(),
            goal: el('goal').value.trim(), ...selection };
        const key = JSON.stringify(input);
        if (request?.key !== key) request = { key, id: crypto.randomUUID() };
        el('inputs').disabled = true;
        error('');
        try {
            const result = await api('/runs', { ...input, requestId: request.id });
            request = null;
            await catalog();
            select(result.id);
            if (window.innerWidth <= 820) el('title').scrollIntoView({block: 'center'});
        } catch (e) { error(e.message); }
        finally { el('inputs').disabled = false; }
    };
    (async () => {
        await catalog();
        el('inputs').disabled = false;
        mode();
        const last = localStorage.getItem('agctor-coding-run');
        select(home.runs.some(r => r.id === last) ? last : '');
    })().catch(e => error(e.message));
})();
