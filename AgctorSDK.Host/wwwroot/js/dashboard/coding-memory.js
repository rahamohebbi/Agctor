// Inspect the normalized retrieval snapshot without calling a RAG backend from the browser.
'use strict';
window.createCodingMemory = function ({ el, api, make, getHead }) {
    const launch = el('memory'), dialog = el('memory-dialog'), body = el('memory-body');
    if (!launch || !dialog) return;
    const kinds = { chat: 'Messages', source: 'Source files', memory: 'Project memory', check: 'Visual checks' };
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
    launch.onclick = async () => {
        const id = getHead(), request = ++version;
        if (!id) return;
        body.replaceChildren(make('p', 'Reading chat memory…'));
        if (!dialog.open) dialog.showModal();
        try {
            const data = await api('/runs/' + encodeURIComponent(id) + '/memory');
            if (request !== version || id !== getHead() || !dialog.open) return;
            render(data);
        } catch {
            if (request === version) body.replaceChildren(make('p', 'Could not read this chat’s memory.'), action('Retry', launch.onclick));
        }
    };
    function render({ nodes, links, focus, lookback, snapshot }) {
        if (!nodes.length) {
            body.replaceChildren(make('p', 'No messages match the projects currently attached to this chat.'));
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
            stats.textContent = (snapshot.limited ? 'Partial index' : 'Last index') + ' · ' + fmt(snapshot.files) +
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
            ' messages in attached projects. Select an item to explore its connections.', 'cm-note');
        body.replaceChildren(bar, layout, note);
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
