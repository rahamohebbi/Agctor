(() => {
    'use strict';
    const el = name => document.getElementById('cc-' + name);
    const form = el('form');
    const live = el('live'), work = live.closest('.cc-work');
    const phases = {
        Discuss: ['Assistant', 'Reading project context'],
        Ignore: ['Reviewer', 'Closing proposal'],
        Revert: ['Editor', 'Restoring original files'],
        Index: ['Indexer', 'Mapping the project'],
        Plan: ['Planner', 'Planning the changes'],
        Code: ['Coder', 'Drafting changes'],
        Review: ['Reviewer', 'Processing your feedback'],
        Apply: ['Editor', 'Saving approved changes'],
        Verify: ['Verifier', 'Checking saved files']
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
        if (!response.ok) throw new Error(result.error || result.title || 'Request failed (' + response.status + ')');
        return result;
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
    const feed = el('feed'), goal = el('goal'), project = el('project'), mode = el('mode');
    // A running host can serve updated static scripts before it reloads the compiled Razor page.
    const photos = window.createCodingPhotos?.({ el, api, button, make, error, controls });
    if (!photos) {
        form.querySelector('#cc-add-photo')?.setAttribute('disabled', '');
        form.after(make('p', 'Restart AGCTOR and refresh this page to enable photo attachments.', 'cc-hint'));
    }
    const chosen = () => project.value === ':new' ? el('name').value.trim() : project.value;
    function button(label, click, primary = false) {
        const b = make('button', label, primary ? 'cc-btn cc-primary' : 'cc-btn');
        b.type = 'button';
        b.onclick = click;
        return b;
    }
    function controls() {
        el('send').disabled = busy || !!watching || !home || photos?.ready() === false;
        el('stop').hidden = !watching || ['Apply', 'Revert'].includes(watching.phase);
        el('stop').disabled = busy;
        el('graph').disabled = !head;
        project.disabled = busy;
        el('name').disabled = busy || !!head;
        el('new').disabled = busy;
        el('messages').querySelectorAll('.cc-decision').forEach(b => {
            b.disabled = busy || !!watching && b.dataset.run !== watching.id;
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
        el('graph-goal').textContent = run?.input.goal || chosen();
        el('events').replaceChildren();
        dialog.showModal();
        const graph = viewer = window.AgctorAgentRunGraph.create(el('viewer'), { layoutKey: 'coding/' + id });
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
    function message(run) {
        const s = run.state;
        const item = make('article', '', 'cc-turn');
        item.id = 'cc-turn-' + run.id;
        item.dataset.revision = run.revision;
        const header = make('div', '', 'cc-byline');
        header.append(make('strong', 'AGCTOR'), make('span', [s.input.model, s.server?.name].filter(Boolean).join(' · ')),
            button('Graph', () => openGraph(run.id)));
        const user = make('div', s.input.goal, 'cc-user');
        if (s.photoCount && photos) user.append(photos.history(run.id, s.photoCount));
        item.append(user, header);
        if (s.answer) item.append(markdown(s.answer));
        else {
            if (s.plan?.summary && s.changes.length) item.append(make('p', s.plan.summary));
            item.append(make('p', run.summary, run.status === 'failed' ? 'cc-danger' : ''));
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
            item.append(details);
        }
        if (s.limited && !sources?.length) item.append(make('p', 'Partial index. Some project files were omitted.'));
        if (s.test) item.append(make('pre', s.test, 'cc-command'));
        if (s.output) item.append(make('pre', s.output));
        if (s.changes.length) {
            const patch = make('section', '', 'cc-patch');
            patch.append(make('strong', s.changes.length + (s.changes.length === 1 ? ' file' : ' files') +
                ' · ' + (s.disposition || (s.applied ? 'merged' : 'draft'))));
            for (const file of s.changes) {
                const panel = make('details', '');
                panel.append(make('summary', (file.hash ? 'Edit ' : 'Create ') + file.path + ' · ' + file.check));
                for (const edit of file.edits) {
                    if (edit.search) panel.append(make('pre', edit.search.split('\n').map(l => '− ' + l).join('\n'), 'remove'));
                    panel.append(make('pre', edit.replace.split('\n').map(l => '+ ' + l).join('\n'), 'add'));
                }
                patch.append(panel);
            }
            item.append(patch);
        }
        const actions = make('div', '', 'cc-actions');
        function decide(label, action, data, primary) {
            const b = button(label, () => {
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
            decide('Merge into project', 'changes', { choice: 'merge' }, true);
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
        const node = message(run);
        if (prev) {
            const opened = new Set([...prev.querySelectorAll('.cc-patch details[open]')].map(d => d.firstChild.textContent));
            for (const d of node.querySelectorAll('.cc-patch details')) d.open = opened.has(d.firstChild.textContent);
            prev.replaceWith(node);
        }
        else el('messages').append(node);
        window.AgctorDiagrams.enhance(node);
    }
    function showProjects(selected) {
        project.replaceChildren(new Option('Choose project', ''), new Option('＋ New project', ':new'),
            ...home.projects.map(name => new Option(name, name)));
        project.value = selected || '';
        el('name').hidden = project.value !== ':new';
    }
    function history() {
        const seen = new Set();
        const rows = [];
        for (const r of home.runs) {
            if (seen.has(r.threadId)) continue;
            seen.add(r.threadId);
            const row = button('', () => { if (!busy) open(r); });
            const first = home.runs.find(t => t.id === r.threadId) || r;
            row.append(make('strong', first.input.goal), make('small', r.input.project + ' · ' + r.status));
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
        localStorage.setItem('agctor-coding-run', id);
        history();
        controls();
    }
    async function open(r, keepDraft = false) {
        reset(r.id, keepDraft);
        const v = version;
        const name = r.input.project;
        showProjects(home.projects.includes(name) ? name : ':new');
        el('name').value = name;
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
            activity(run);
            render(run);
            el('status').textContent = run.status !== 'waiting' ? '' :
                run.phase === 'Review' ? 'Choose a review action above. Cancel keeps your message and leaves the files unchanged.' :
                'Choose an action above to continue. You can type your next message now.';
            bottom();
            if (run.isTerminal) {
                activity();
                const data = await api();
                if (v !== version) return;
                home = data;
                const name = run.state.input.project;
                if (home.projects.includes(name)) showProjects(name);
                watching = null;
                history();
                controls();
                return;
            }
            controls();
        } catch (e) {
            if (v !== version) return;
            activity();
            el('status').textContent = 'Reconnecting… ' + e.message;
        }
        if (v === version) timer = setTimeout(() => poll(id, v), watching.status === 'waiting' ? 8000 : 1600);
    }
    async function submitAction(id, action, data) {
        if (busy) return;
        const v = ++version;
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
        goal.focus();
    }
    el('stop').onclick = () => submitAction(watching.id, 'cancel', {});
    el('new').onclick = () => { reset(''); goal.focus(); };
    project.onchange = () => {
        reset('', !head);
        el('name').hidden = project.value !== ':new';
        el('name').value = '';
        if (!el('name').hidden) el('name').focus();
        else if (project.value) localStorage.setItem('agctor-coding-project', project.value);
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
        if (busy || watching || (!goal.value.trim() && !photos?.count)) return;
        if (photos && !photos.ready()) { photos.refresh(); return; }
        const selection = window.ollamaPicker.selection();
        if (!selection) { picker.showModal(); return; }
        const name = chosen();
        if (!name) { (project.value === ':new' ? el('name') : project).focus(); return error('Choose a project or enter a new folder name.'); }
        const draft = goal.value;
        const attached = photos?.snapshot() || [];
        const input = { project: name, create: project.value === ':new', mode: draft.trim() ? mode.value : 'ask',
            goal: draft.trim() || 'Explain what you see in the attached photos in the context of this project.',
            parentId: head || null, ...selection };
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
            head = result.id;
            home.runs.unshift({ id: head, threadId, input, status: 'queued' });
            localStorage.setItem('agctor-coding-run', head);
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
    (async () => {
        home = await api();
        const last = localStorage.getItem('agctor-coding-run');
        const r = home.runs.find(t => t.id === last);
        if (r) await open(home.runs.find(t => t.threadId === r.threadId), true);
        else {
            const saved = localStorage.getItem('agctor-coding-project');
            showProjects(home.projects.includes(saved) ? saved : '');
            reset('', true);
        }
        labelModel();
    })().catch(e => error(e.message));
})();
