import { arrange, SourceNetwork } from './source-network.js';

const palette = { Code: '#8dafFF', UI: '#3fdaca', Tests: '#c39aff', Docs: '#ffc477', Config: '#f890ac' };
function category(path) {
    if (/(^|[./_-])(?:[\w]*tests?|specs?|__tests__)([./_-]|$)/i.test(path)) return 'Tests';
    if (/\.(md|txt)$/i.test(path)) return 'Docs';
    if (/\.(css|scss|cshtml|razor|html|tsx|jsx|vue|svelte)$/i.test(path) || /(^|\/)wwwroot\//i.test(path)) return 'UI';
    if (/\.(json|xml|toml|ya?ml|props|targets|slnx?|[a-z]*proj)$/i.test(path)) return 'Config';
    return 'Code';
}

const fmt = n => n.toLocaleString();
function element(tag, text, cls) {
    const el = document.createElement(tag);
    if (text) el.textContent = text;
    if (cls) el.className = cls;
    return el;
}
function button(text, action, label) {
    const b = element('button', text);
    b.type = 'button';
    b.onclick = action;
    if (label) {
        b.title = label;
        b.setAttribute('aria-label', label);
    }
    return b;
}
function dot(color) {
    const el = element('i');
    el.style.background = color;
    return el;
}

class SourceGraph extends HTMLElement {
    static observedAttributes = ['project'];

    connectedCallback() {
        const find = selector => this.querySelector(selector);
        this.stage = find('.sg-stage');
        this.content = find('.sg-content');
        this.footer = find('.sg-footer');
        this.message = find('.sg-message');
        this.status = find('.sg-status');
        this.counts = find('.sg-counts');
        this.list = find('.sg-list');
        this.heading = find('.sg-heading');
        this.detail = find('.sg-detail');
        this.search = find('input');
        this.refresh = find('.sg-refresh');
        this.legend = find('.sg-legend');
        this.backButton = find('[data-view="back"]');
        this.backButton.onclick = () => this.goBack();
        this.focusButton = find('[data-view="focus"]');
        this.focusButton.onclick = () => {
            this.focused = !this.focused;
            this.update(true);
        };
        this.refresh.onclick = () => this.load(this.nodes?.[this.selected]?.path);
        this.search.oninput = () => this.browse(this.search.value, this.kind);
        this.search.onkeydown = event => {
            if (event.key === 'Enter') {
                event.preventDefault();
                if (this.selected < 0 && this.results.length) this.select(this.results[0].id);
            }
        };
        this.onkeydown = event => {
            if (event.key === '/' && event.target !== this.search && !event.metaKey && !event.ctrlKey) {
                event.preventDefault();
                this.search.focus();
            }
            if (event.key === 'Escape' && !document.fullscreenElement && !this.content.hidden &&
                (this.selected >= 0 || this.search.value || this.kind)) {
                event.preventDefault();
                event.stopPropagation();
                if (!event.repeat) this.goBack();
            }
        };
        this.lifetime = new AbortController();
        const expand = find('[data-view="expand"]');
        expand.hidden = !document.fullscreenEnabled;
        expand.onclick = async () => {
            try {
                if (document.fullscreenElement === this) await document.exitFullscreen();
                else await this.requestFullscreen();
            } catch {
                this.status.textContent = 'Full screen unavailable';
            }
        };
        this.addEventListener('fullscreenchange', () => {
            expand.title = document.fullscreenElement === this ? 'Exit full screen' : 'Full screen';
            expand.setAttribute('aria-label', expand.title);
        }, { signal: this.lifetime.signal });
        this.load();
    }

    disconnectedCallback() {
        this.lifetime.abort();
        this.request?.abort();
    }

    attributeChangedCallback(name, previous, value) {
        if (this.lifetime && this.isConnected && previous !== value) this.load();
    }

    async load(path) {
        this.request?.abort();
        this.request = new AbortController();
        const { signal } = this.request;
        const project = this.getAttribute('project');
        this.nodes = this.network = null;
        this.ranked = this.results = [];
        this.selected = -1;
        this.focused = false;
        this.direction = 'All';
        this.search.value = this.kind = '';
        this.history = [];
        this.counts.replaceChildren();
        this.detail.replaceChildren();
        this.list.replaceChildren();
        this.legend.replaceChildren();
        this.heading.replaceChildren();
        this.status.textContent = '';
        this.status.title = '';
        this.content.hidden = this.footer.hidden = true;
        this.message.hidden = false;
        this.message.textContent = project ? 'Checking project files…' : 'Select a project to explore its source code.';
        this.refresh.disabled = true;
        if (!project) return;
        try {
            const response = await fetch(this.dataset.endpoint, {
                method: 'POST', signal,
                headers: { 'Content-Type': 'application/json', 'X-Agctor-Coding': '1' },
                body: JSON.stringify({ project, includeGraph: true })
            });
            if (!response.ok) throw new Error('Index unavailable');
            const map = await response.json();
            signal.throwIfAborted();
            if (!map.paths.length) {
                this.message.textContent = 'No supported source files found in this project.';
                return;
            }
            this.message.textContent = 'Arranging ' + fmt(map.paths.length) + ' files…';
            const nodes = map.paths.map((path, id) => {
                const kind = category(path), symbols = map.symbols[id];
                return {
                    id, path, kind, name: path.split('/').pop(), color: palette[kind], symbols,
                    links: map.neighbors[id], outgoing: new Set(map.references[id]), chunks: map.chunks[id],
                    terms: [path, ...symbols].join('\n').toLowerCase()
                };
            });
            await arrange(nodes, signal);
            signal.throwIfAborted();
            this.nodes = nodes;
            const names = new Set(), duplicates = new Set();
            for (const n of nodes) {
                if (names.has(n.name)) duplicates.add(n.name);
                names.add(n.name);
            }
            for (const n of nodes) n.label = duplicates.has(n.name) ? n.path.split('/').slice(-2).join('/') : n.name;
            this.ranked = [...nodes].sort((a, b) => b.links.length - a.links.length);
            const total = count => nodes.reduce((sum, n) => sum + count(n), 0);
            const counts = {
                files: nodes.length, symbols: total(n => n.symbols.length),
                links: total(n => n.links.length) / 2, chunks: total(n => n.chunks)
            };
            for (const [label, count] of Object.entries(counts)) {
                const stat = element('span');
                stat.append(element('strong', fmt(count)), ' ' + label);
                this.counts.append(stat);
            }
            this.status.textContent = map.limited ? 'Partial index' : map.persisted ? 'Index saved' : 'In memory only';
            this.status.classList.toggle('sg-warning', map.limited || !map.persisted);
            this.status.title = fmt(map.reused) + ' unchanged files reused. ' +
                (map.limited ? 'Scan limit reached. Some files are missing.' : 'All eligible files scanned.');
            this.message.hidden = true;
            this.content.hidden = this.footer.hidden = false;
            for (const [name, color] of Object.entries(palette)) {
                const count = nodes.filter(n => n.kind === name).length;
                if (!count) continue;
                const toggle = button(name, () => this.browse(this.search.value, this.kind === name ? '' : name));
                toggle.dataset.kind = name;
                toggle.title = 'Filter ' + fmt(count) + ' ' + name + ' files';
                toggle.prepend(dot(color));
                this.legend.append(toggle);
            }
            this.network = new SourceNetwork(this.stage, nodes, id => this.select(id), signal);
            this.selected = path ? map.paths.indexOf(path) : -1;
            this.update(true);
        } catch (error) {
            if (signal.aborted) return;
            this.content.hidden = this.footer.hidden = true;
            this.message.hidden = false;
            this.message.replaceChildren('Could not load the source graph. ', button('Try again', () => this.load(path)));
        } finally {
            if (!signal.aborted) this.refresh.disabled = false;
        }
    }

    browse(query = '', kind = '') {
        this.history = [];
        this.kind = kind;
        this.selected = -1;
        this.focused = false;
        this.search.value = query;
        this.update(true);
    }

    select(id) {
        if (id < 0) return this.goBack();
        if (id === this.selected) return;
        this.history.push({
            id: this.selected, query: this.search.value, kind: this.kind, focused: this.focused,
            direction: this.direction, viewport: this.network.viewport(),
            symbolsOpen: this.detail.querySelector('details')?.open,
            rowCount: this.list.querySelectorAll('.sg-row').length,
            listTop: this.list.scrollTop, panelTop: this.detail.parentElement.scrollTop
        });
        const filtered = this.kind || this.search.value;
        this.search.value = this.kind = '';
        this.selected = id;
        this.direction = 'All';
        if (filtered) this.focused = this.nodes[id].links.length > 0;
        this.update(filtered);
        this.backButton.focus({ preventScroll: true });
    }

    goBack() {
        const previous = this.history.pop();
        if (previous) {
            this.kind = previous.kind;
            this.search.value = previous.query;
            this.selected = previous.id;
            this.focused = previous.focused;
            this.direction = previous.direction;
            this.update(true, previous);
            this.network.restoreViewport(previous.viewport);
            this.list.scrollTop = previous.listTop;
            this.detail.parentElement.scrollTop = previous.panelTop;
        } else {
            this.browse();
        }
        const target = this.selected >= 0 ? this.backButton : this.search.value ? this.search : this.network.canvas;
        target.focus({ preventScroll: true });
    }

    update(refit, previous) {
        const active = this.nodes[this.selected], term = this.search.value.trim().toLowerCase();
        const filtered = term || this.kind;
        const parent = this.history.at(-1);
        const destination = this.nodes[parent?.id]?.path || (parent?.query || parent?.kind ? 'filtered files' : 'all files');
        this.backButton.disabled = !active;
        this.backButton.title = active ? 'Back to ' + destination + ' (Esc)' : 'No previous file';
        for (const toggle of this.legend.children) toggle.setAttribute('aria-pressed', toggle.dataset.kind === this.kind);
        this.focusButton.hidden = !active?.links.length;
        this.focusButton.setAttribute('aria-pressed', this.focused);
        this.focusButton.textContent = this.focused ? 'Show all files' : 'Focus connections';
        this.detail.replaceChildren();
        this.detail.parentElement.scrollTop = 0;
        if (active) {
            const linked = active.links.map(id => this.nodes[id]);
            this.inspect(active, linked, refit, previous);
        } else {
            const files = filtered ? this.ranked.filter(n => (!this.kind || n.kind === this.kind) && n.terms.includes(term)) : this.ranked;
            if (term) {
                const score = n => n.name.toLowerCase() === term ? 3 : n.name.toLowerCase().startsWith(term) ? 2 :
                    n.symbols.some(s => s.toLowerCase().startsWith(term)) ? 1 : 0;
                files.sort((a, b) => score(b) - score(a));
            }
            this.network.show(files, -1, false, refit);
            this.rows(filtered ? 'Matching files' : 'Most connected', files, term, previous?.rowCount);
        }
    }

    inspect(file, linked, refit, previous) {
        const nav = element('div', '', 'sg-nav');
        const back = button('← Back', () => this.goBack(), this.backButton.title);
        nav.append(back, button('All files', () => this.browse()));
        const name = element('strong', file.name);
        name.prepend(dot(file.color));
        this.detail.append(nav, name, element('div', file.path, 'sg-path'),
            element('small', file.kind + ' · ' + fmt(file.links.length) + ' links · ' + fmt(file.chunks) + ' chunks'));
        if (file.symbols.length) {
            const symbols = element('details');
            symbols.open = !!previous?.symbolsOpen;
            symbols.append(element('summary', 'Symbols (' + fmt(file.symbols.length) + ')'),
                element('div', file.symbols.join('  ·  '), 'sg-symbols'));
            this.detail.append(symbols);
        }
        const tabs = element('div', '', 'sg-tabs');
        const outgoing = linked.filter(n => file.outgoing.has(n.id));
        const incoming = linked.filter(n => n.outgoing.has(file.id));
        const options = { All: linked, References: outgoing, 'Referenced by': incoming };
        const choose = (key, rowCount) => {
            this.direction = key;
            for (const tab of tabs.children) tab.setAttribute('aria-pressed', tab.textContent === key);
            const matches = options[key];
            this.network.show(this.focused ? matches : this.ranked, file.id, this.focused, refit, matches);
            this.rows('Connections', matches, '', rowCount);
        };
        for (const key of Object.keys(options)) tabs.append(button(key, () => choose(key)));
        this.detail.append(tabs);
        choose(this.direction, previous?.rowCount);
    }

    rows(title, files, term, rowCount) {
        this.results = files;
        this.heading.replaceChildren(title, element('span', fmt(files.length)));
        this.list.replaceChildren();
        this.list.scrollTop = 0;
        if (!files.length) {
            this.list.append(element('p', this.selected >= 0 ? 'No connections in this direction.' : 'No files match these filters.'));
            if (this.selected < 0) this.list.append(button('Clear filters', () => this.browse()));
            return;
        }
        const more = (start, size = 50) => {
            const group = files.slice(start, start + size);
            for (const file of group) {
                const row = button('', () => this.select(file.id));
                row.title = file.path;
                row.onpointerenter = () => this.network?.preview(file.id);
                row.onpointerleave = () => this.network?.preview(-1);
                row.onfocus = row.onpointerenter;
                row.onblur = row.onpointerleave;
                row.className = 'sg-row';
                const description = element('span');
                const match = term && file.symbols.find(s => s.toLowerCase().includes(term));
                const folder = file.path.slice(0, -file.name.length - 1);
                description.append(element('strong', file.name), element('small', match || folder || 'Project root'));
                const count = element('span', fmt(file.links.length));
                count.setAttribute('aria-label', fmt(file.links.length) + ' links');
                row.append(dot(file.color), description, count);
                this.list.append(row);
            }
            if (start + group.length < files.length) {
                const next = button('Show more', () => {
                    next.remove();
                    more(start + group.length);
                    this.list.children[start + group.length].focus({ preventScroll: true });
                });
                this.list.append(next);
            }
        };
        more(0, rowCount || 50);
    }
}

customElements.define('agctor-source-graph', SourceGraph);
