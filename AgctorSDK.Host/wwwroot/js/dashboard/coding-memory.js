// Inspect the normalized retrieval snapshot without calling a RAG backend from the browser.
'use strict';
window.createCodingMemory = function ({ el, api, make, getHead, getProjects }) {
    const launch = el('memory'), dialog = el('memory-dialog'), body = el('memory-body');
    if (!launch || !dialog) return;
    const kinds = { chat: 'Messages', source: 'Files retrieved', memory: 'Saved knowledge', check: 'Visual checks' };
    const action = (text, handler, cls = 'cc-btn') => {
        const b = make('button', text, cls);
        b.type = 'button';
        b.onclick = handler;
        return b;
    };
    let version = 0;
    dialog.onclose = () => { version++; body.replaceChildren(); };
    el('memory-close').onclick = () => dialog.close();
    el('context-map').onclick = () => { el('context').click(); launch.click(); };
    // Warm only attached projects. Keep refreshes sequential and stop polling hidden tabs.
    // The server revalidates content hashes on every retrieval, even without this timer.
    let timer, active = '', warming = false;
    launch.refreshProjects = () => {
        const key = JSON.stringify(getProjects());
        if (key === active) return;
        active = key;
        clearTimeout(timer);
        if (dialog.open) dialog.close();
        if (getProjects().length) timer = setTimeout(warm, 500);
    };
    async function warm() {
        if (warming || !getProjects().length) return;
        warming = true;
        const key = active;
        try {
            for (const project of getProjects()) {
                if (key !== active || document.hidden || dialog.open) break;
                try { await api('/source-index', { project }); }
                catch { /* The interactive view reports errors and offers a retry. */ }
            }
        } finally {
            warming = false;
            clearTimeout(timer);
            if (getProjects().length) timer = setTimeout(warm, key === active ? 60000 : 500);
        }
    }
    launch.onclick = () => open(!getHead());
    async function open(explore, project = getProjects()[0]) {
        const id = getHead(), request = ++version;
        const tabs = make('div', '', 'cm-options');
        const chat = action('Chat memory', () => open(false));
        const source = action('Source index', () => open(true));
        chat.disabled = !id;
        source.disabled = !project;
        chat.setAttribute('aria-pressed', String(!explore));
        source.setAttribute('aria-pressed', String(explore));
        tabs.append(chat, source);
        if (explore) {
            const selector = make('select', '', 'cc-btn');
            selector.setAttribute('aria-label', 'Indexed project');
            for (const name of getProjects()) selector.add(new Option(name, name));
            selector.value = project;
            selector.onchange = () => open(true, selector.value);
            tabs.append(selector, action('Refresh', () => open(true, project)));
        }
        const panel = make('div');
        panel.setAttribute('aria-live', 'polite');
        panel.append(make('p', explore ? 'Checking project files…' : 'Reading chat memory…'));
        body.replaceChildren(tabs, panel);
        if (!dialog.open) dialog.showModal();
        try {
            const data = explore ? await api('/source-index', { project, includeGraph: true })
                : await api('/runs/' + encodeURIComponent(id) + '/memory');
            if (request !== version || id !== getHead() || !dialog.open) return;
            if (explore) renderIndex(panel, data);
            else render(panel, data);
        } catch {
            if (request === version) panel.replaceChildren(make('p', explore ? 'Could not refresh the source index.' :
                'Could not read this chat’s memory.'), action('Retry', () => open(explore, project)));
        }
    }

    function renderIndex(panel, { paths, chunks, neighbors, limited, persisted, reused }) {
        const sum = numbers => numbers.reduce((total, n) => total + n, 0);
        const links = sum(neighbors.map(group => group.length)) / 2;
        const fmt = n => n.toLocaleString();
        const counts = make('p', (limited ? 'Partial index' : 'Eligible source') + ' · ' + fmt(paths.length) +
            ' files · ' + fmt(sum(chunks)) + ' chunks · ' + fmt(links) + ' links', 'cm-counts');
        const note = make('p', (persisted ? 'Index saved locally' : 'In memory only') + ' · ' + fmt(reused) +
            ' unchanged files reused. Links are inferred from symbols, file references and project dependencies.', 'cm-note');
        if (!paths.length) {
            panel.replaceChildren(counts, make('p', 'No supported source files found.'), note);
            return;
        }
        const layout = make('div', '', 'cm-layout cm-index');
        const files = make('section', '', 'cm-results'), details = make('section', '', 'cm-results');
        const search = make('input');
        search.type = 'search';
        search.placeholder = 'Find any indexed file or folder';
        search.setAttribute('aria-label', search.placeholder);
        const list = make('div', '', 'cm-list'), pager = make('div', '', 'cm-pager');
        files.append(search, list, pager);
        layout.append(files, details);
        panel.replaceChildren(counts, layout, note);
        const names = paths.map(p => p.split('/').pop());
        let selected = -1, page = 0, matches = [];
        const size = 50;
        // Show every path in folder order but only the focused edges. The matching
        // list and all neighbors are also available as keyboard-accessible buttons.
        const canvas = make('canvas', '', 'cm-map');
        canvas.width = 800;
        canvas.height = 360;
        canvas.setAttribute('aria-hidden', 'true');
        const hint = make('small', '', 'cm-map-hint');
        const pen = canvas.getContext('2d');
        const columns = Math.ceil(Math.sqrt(paths.length * 2));
        const dx = canvas.width / columns, dy = canvas.height / Math.ceil(paths.length / columns);
        const x = i => (i % columns + .5) * dx, y = i => (Math.floor(i / columns) + .5) * dy;
        const radius = Math.min(7, dx * .31, dy * .31);
        function point(event) {
            const bounds = canvas.getBoundingClientRect();
            const col = Math.floor((event.clientX - bounds.left) * canvas.width / bounds.width / dx);
            const row = Math.floor((event.clientY - bounds.top) * canvas.height / bounds.height / dy);
            const i = row * columns + col;
            return col >= 0 && col < columns && i >= 0 && i < paths.length ? i : -1;
        }
        function describe(i) {
            hint.textContent = i < 0 ? 'One dot per indexed file. Select a dot to trace its links.' : paths[i];
        }
        canvas.onpointermove = event => describe(point(event));
        canvas.onpointerleave = () => describe(-1);
        canvas.onclick = event => {
            const i = point(event);
            if (i !== -1) focusFile(i);
        };
        function draw() {
            if (!pen || selected < 0) return;
            const style = getComputedStyle(canvas);
            const accent = style.getPropertyValue('--accent').trim() || '#5744d6';
            const green = style.getPropertyValue('--green').trim() || '#18765b';
            pen.clearRect(0, 0, canvas.width, canvas.height);
            function dot(i, color, r) {
                pen.fillStyle = color;
                pen.beginPath();
                pen.arc(x(i), y(i), r, 0, 2 * Math.PI);
                pen.fill();
            }
            const visible = new Set(matches);
            const matched = search.value.trim() ? accent : '#9196a393';
            for (let i = 0; i < paths.length; i++) dot(i, visible.has(i) ? matched : '#9196a327', radius);
            pen.strokeStyle = green;
            pen.globalAlpha = .35;
            pen.lineWidth = 1.8;
            pen.beginPath();
            for (const i of neighbors[selected]) {
                pen.moveTo(x(selected), y(selected));
                pen.lineTo(x(i), y(i));
            }
            pen.stroke();
            pen.globalAlpha = 1;
            for (const i of neighbors[selected]) dot(i, green, radius * 1.28);
            dot(selected, accent, radius * 1.7);
        }
        function row(i) {
            const button = action('', () => focusFile(i), 'cm-item');
            button.dataset.kind = 'source';
            button.title = paths[i];
            button.setAttribute('aria-pressed', String(i === selected));
            button.append(make('strong', names[i]), make('span', paths[i]),
                make('small', chunks[i] + ' chunks · ' + neighbors[i].length + ' links'));
            return button;
        }
        function showPage() {
            const start = page * size;
            list.replaceChildren(...matches.slice(start, start + size).map(row));
            if (!matches.length) list.append(make('p', 'No matching files.'));
            const back = action('Previous', () => { page--; showPage(); list.scrollTop = 0; });
            const next = action('Next', () => { page++; showPage(); list.scrollTop = 0; });
            back.disabled = !page;
            next.disabled = start + size >= matches.length;
            pager.replaceChildren(back, make('small', fmt(matches.length) + ' matches'), next);
            pager.hidden = matches.length <= size;
        }
        function focusFile(i) {
            selected = i;
            const title = make('div', '', 'cm-focus');
            title.append(make('b', paths[i]), make('small', chunks[i] + ' chunks · ' + neighbors[i].length + ' connected files'));
            const branches = make('div', '', 'cm-list cm-branches');
            if (!neighbors[i].length) branches.append(make('p', 'No inferred links for this file.'));
            else branches.append(...neighbors[i].map(row));
            describe(-1);
            details.replaceChildren(title, canvas, hint, branches);
            draw();
            showPage();
        }
        search.oninput = () => {
            const term = search.value.trim().toLowerCase();
            page = 0;
            matches = paths.flatMap((p, i) => p.toLowerCase().includes(term) ? [i] : []);
            showPage();
            list.scrollTop = 0;
            draw();
        };
        search.oninput();
        focusFile(neighbors.reduce((best, edges, i) => edges.length > neighbors[best].length ? i : best, 0));
    }
    function render(panel, { nodes, links, focus, lookback, snapshot }) {
        if (!nodes.length) {
            panel.replaceChildren(make('p', 'No messages match the projects currently attached to this chat.'));
            return;
        }
        const index = new Map(nodes.map(n => [n.id, n]));
        const neighbors = new Map(nodes.map(n => [n.id, []]));
        for (const link of links) {
            if (!index.has(link.from) || !index.has(link.to)) continue;
            neighbors.get(link.from).push({ node: index.get(link.to), label: link.relation });
            neighbors.get(link.to).push({ node: index.get(link.from), label: link.relation });
        }
        const bar = make('div', '', 'cm-options');
        const latest = action('Latest message', () => select(focus));
        latest.disabled = !focus;
        const all = action('Chat history', () => select(null));
        const stats = make('span', '');
        if (snapshot) {
            const fmt = n => n.toLocaleString();
            stats.textContent = (snapshot.limited ? 'Partial index' : 'Last source scan') + ' · ' + fmt(snapshot.files) +
                ' files · ' + fmt(snapshot.vectors) + ' chunks · ' + fmt(snapshot.links) + ' links';
            stats.title = snapshot.ranking || '';
        }
        bar.append(latest, all, stats);
        const layout = make('div', '', 'cm-layout');
        const graph = make('div', '', 'cm-stage');
        const tree = make('div', '', 'cm-tree');
        const pivot = make('div', '', 'cm-pivot');
        const side = make('section', '', 'cm-results');
        const search = make('input', '');
        search.type = 'search';
        search.placeholder = 'Filter connections';
        search.setAttribute('aria-label', 'Filter connections');
        const list = make('div', '', 'cm-list');
        const caption = make('div', '', 'cm-caption');
        const controls = new Map();
        let key, kind, entries;
        const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
        svg.setAttribute('viewBox', '0 0 100 100');
        svg.setAttribute('preserveAspectRatio', 'none');
        svg.setAttribute('aria-hidden', 'true');
        tree.append(svg, pivot);
        for (const [i, name] of Object.keys(kinds).entries()) {
            const b = action('', () => { kind = name; search.value = ''; populate(); }, 'cm-node');
            b.dataset.kind = name;
            const line = document.createElementNS(svg.namespaceURI, 'path');
            line.setAttribute('d', 'M50 50 Q50 ' + (i<2 ? 22 : 78) + ' ' + (i%2 ? 78 : 22) + ' ' + (i<2 ? 20 : 80));
            line.setAttribute('vector-effect', 'non-scaling-stroke');
            svg.append(line);
            controls.set(name, { b, line });
            tree.append(b);
        }
        graph.append(tree, caption);
        side.append(search, list);
        layout.append(graph, side);
        const note = make('p', 'Saved retrievals from the last ' + lookback +
            ' messages. Files retrieved are excerpts used for a reply. Saved knowledge comes from separate project collections.', 'cm-note');
        panel.replaceChildren(bar, layout, note);
        function select(id) {
            key = id;
            search.value = '';
            const current = index.get(key);
            entries = current ? neighbors.get(key) : nodes.map(node => ({node, label:''}));
            latest.setAttribute('aria-pressed', String(!!focus && key === focus));
            all.setAttribute('aria-pressed', String(!key));
            pivot.textContent = !current ? 'This chat' : current.id === focus ? 'Latest' : kinds[current.kind];
            caption.replaceChildren(make('b', current?.label || 'Chat history'),
                make('small', current?.detail || 'All saved connections in this view'));
            if (current?.turn && el('turn-' + current.turn)) caption.append(action('Go to message ↗', () => {
                dialog.close();
                const row = el('turn-' + current.turn);
                row?.scrollIntoView({ block: 'center' });
                if (row) { row.tabIndex = -1; row.focus({ preventScroll: true }); }
            }));
            for (const [name, { b, line }] of controls) {
                const n = entries.filter(item => item.node.kind === name).length;
                b.replaceChildren(make('strong', String(n)), make('span', kinds[name]));
                b.disabled = !n;
                line.style.opacity = n ? '1' : '.22';
            }
            kind = ['chat', 'source', 'memory', 'check'].find(name => !controls.get(name).b.disabled);
            populate();
        }
        function populate() {
            for (const [name, { b, line }] of controls) {
                b.setAttribute('aria-pressed', String(kind === name));
                line.classList.toggle('cm-active', kind === name);
            }
            const term = search.value.trim().toLowerCase();
            const rows = [];
            for (const {node, label} of entries) {
                if (term ? !(node.label + ' ' + node.detail + ' ' + label).toLowerCase().includes(term) : kind !== node.kind) continue;
                const row = action('', () => { select(node.id); caption.tabIndex = -1; caption.focus(); }, 'cm-item');
                row.dataset.kind = node.kind;
                row.append(make('small', label || kinds[node.kind]), make('strong', node.label), make('span', node.detail));
                row.title = node.detail;
                rows.push(row);
            }
            list.replaceChildren(...(rows.length ? rows : [make('p', term ? 'No matching connections.' : 'No connections for this message yet.')]));
            list.scrollTop = 0;
        }
        search.oninput = populate;
        select(focus);
    }
    return launch;
};
