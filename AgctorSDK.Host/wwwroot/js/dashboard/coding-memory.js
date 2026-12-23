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
    const source = el('memory-source'), chat = el('memory-chat'), selector = el('memory-project');
    const graphPanel = el('memory-graph'), graph = graphPanel.querySelector('agctor-source-graph');
    dialog.onclose = () => {
        version++;
        graph.removeAttribute('project');
        body.replaceChildren();
    };
    dialog.addEventListener('keydown', event => {
        if (event.key === '/' && !graphPanel.hidden && !event.defaultPrevented && !graph.contains(event.target)
            && !event.metaKey && !event.ctrlKey) {
            event.preventDefault();
            graph.querySelector('input').focus();
        }
    });
    el('memory-close').onclick = () => dialog.close();
    el('context-map').onclick = () => { el('context').click(); open(false); };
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
    launch.onclick = () => open(true);
    source.onclick = () => open(true);
    chat.onclick = () => open(false);
    selector.onchange = () => graph.setAttribute('project', selector.value);

    async function open(explore) {
        const id = getHead(), request = ++version, projects = getProjects();
        if (!dialog.open) selector.replaceChildren(...projects.map(name => new Option(name, name)));
        explore = projects.length > 0 && (explore || !id);
        source.disabled = !projects.length;
        chat.disabled = !id;
        source.setAttribute('aria-pressed', String(explore));
        chat.setAttribute('aria-pressed', String(!explore));
        selector.hidden = graphPanel.hidden = !explore;
        body.hidden = explore;
        if (!dialog.open) dialog.showModal();
        if (explore) {
            // Keep graph selection and viewport when switching between memory views.
            graph.setAttribute('project', selector.value);
            return;
        }
        body.replaceChildren(make('p', 'Reading chat memory…'));
        try {
            const data = await api('/runs/' + encodeURIComponent(id) + '/memory');
            if (request !== version || id !== getHead() || !dialog.open) return;
            render(body, data);
        } catch {
            if (request === version) body.replaceChildren(make('p', 'Could not read this chat’s memory.'),
                action('Retry', () => open(false)));
        }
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
