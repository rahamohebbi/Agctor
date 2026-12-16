(() => {
    'use strict';
    const el = id => document.getElementById('op-' + id);
    const server = el('server'), model = document.getElementById('llm-model-select');
    const app = document.getElementById('llm-set-default'), custom = el('custom');
    const manual = ':manual:';
    const memoryKey = 'agctor-coding-model';
    let settings, override = false, editing = null, version = 0, discovery, saving = false;
    const create = (tag, text) => {
        const node = document.createElement(tag);
        node.textContent = text;
        return node;
    };
    function message(text, error = false) {
        el('message').textContent = text;
        el('message').classList.toggle('op-error', error);
    }
    async function api(path, method = 'GET', data, signal) {
        const response = await fetch('/api/ollama' + path, {
            method, signal, cache: 'no-store',
            headers: { 'Content-Type': 'application/json', 'X-Agctor-Coding': '1' },
            body: data ? JSON.stringify(data) : undefined
        });
        const result = await response.json().catch(() => ({}));
        if (!response.ok) throw new Error(result.error || result.message || result.title || 'Could not update Ollama settings.');
        return result;
    }
    function selection() {
        const tag = model.value === manual ? custom.value.trim() : model.value;
        return server.value && tag && !saving ? { serverId: server.value, model: tag } : null;
    }
    // Browser preferences are scoped to the server and the current coding default.
    // Explicit changes to the default take precedence over an older preference.
    function preferences() {
        const baseline = JSON.stringify([settings.effectiveCoding.serverId, settings.effectiveCoding.model]);
        try {
            const saved = JSON.parse(localStorage.getItem(memoryKey));
            if (saved?.baseline === baseline && saved.models && typeof saved.models === 'object') return saved;
        } catch { /* Storage may be disabled or contain a stale value. */ }
        return { baseline, models: {} };
    }
    function remember() {
        if (app || !settings) return;
        const choice = selection();
        if (!choice || !/^[^\s\x00-\x1f\x7f]{1,160}$/.test(choice.model)) return;
        const saved = preferences();
        saved.serverId = choice.serverId;
        saved.models[choice.serverId] = choice.model;
        try { localStorage.setItem(memoryKey, JSON.stringify(saved)); }
        catch { message('Browser storage is unavailable. This selection only applies to this tab.'); }
    }
    function toggleCustom() {
        custom.hidden = model.value !== manual;
        custom.required = !custom.hidden;
    }
    function options(names, tag, pending, vision = []) {
        const items = names.map(name => new Option(name + (vision.includes(name) ? ' · Vision' : ''), name));
        if (tag && !names.includes(tag)) items.unshift(new Option(tag + (pending ? '' : ' (not listed)'), tag));
        model.replaceChildren(new Option('Choose a model', ''), ...items, new Option('Enter model tag…', manual));
        model.value = tag || '';
        toggleCustom();
    }
    function describe(choice) {
        const name = settings.servers.find(s => s.id === choice.serverId)?.name;
        return name + ' · ' + choice.model;
    }
    function defaults() {
        el('defaults').replaceChildren();
        for (const [label, choice] of [['App default', settings.application],
            [settings.coding ? 'Coding default' : 'Coding · follows app', settings.effectiveCoding]]) {
            const item = create('div', describe(choice));
            item.prepend(create('b', label));
            el('defaults').append(item);
        }
        el('inherit').hidden = !settings.coding;
    }
    function edit(item) {
        editing = item?.id || null;
        el('name').value = item?.name || '';
        el('address').value = item?.url || '';
        el('address').readOnly = !!editing && editing === settings.application.serverId;
        el('save').textContent = editing ? 'Save changes' : 'Add server';
        el('cancel').hidden = !editing;
        if (editing) el('name').focus();
        message(el('address').readOnly ? 'To switch the app URL, add a server and set it as the app default.' : '');
    }
    function list() {
        el('list').replaceChildren();
        for (const s of settings.servers) {
            const row = create('div', '');
            row.className = 'op-row';
            const name = create('div', s.name);
            name.append(create('p', s.url));
            const change = create('button', 'Edit'), remove = create('button', 'Remove');
            change.type = remove.type = 'button';
            change.onclick = () => edit(s);
            remove.disabled = [settings.application.serverId, settings.coding?.serverId].includes(s.id);
            if (remove.disabled) remove.title = 'Switch defaults before removing this server.';
            remove.onclick = () => {
                if (confirm('Remove ' + s.name + ' from AGCTOR?')) save('/servers/' + s.id, 'DELETE', null, 'Server removed.');
            };
            row.append(name, change, remove);
            el('list').append(row);
        }
    }
    async function discover(tag, preserve = false) {
        const id = server.value;
        discovery?.abort();
        const request = discovery = new AbortController();
        const info = settings.servers.find(s => s.id === id);
        el('url').textContent = info?.url || '';
        if (!preserve) {
            custom.value = '';
            options([], tag, true);
        }
        const status = el('status');
        status.classList.remove('op-error');
        if (!info) {
            status.textContent = 'The previous server was removed. Choose another server.';
            return;
        }
        status.textContent = 'Checking installed models…';
        let names = [], vision = [];
        try {
            const result = await api('/servers/' + id + '/models', 'GET', null, request.signal);
            if (request !== discovery) return;
            names = result.models;
            vision = result.visionModels || [];
            status.textContent = names.length ? names.length + ' available on ' + info.name : 'No chat models found. Enter a tag or refresh.';
        } catch (e) {
            if (request !== discovery) return;
            status.textContent = e.message;
            status.classList.add('op-error');
        }
        // A response arriving while someone is typing must not discard the manual tag.
        const previous = model.value;
        options(names, previous === manual ? '' : previous, false, vision);
        if (previous === manual) { model.value = manual; toggleCustom(); }
    }
    function suggestion(id) {
        if (!app && settings) {
            const last = preferences().models[id];
            if (typeof last === 'string' && last) return last;
        }
        return [settings.effectiveCoding, settings.application].find(c => c.serverId === id)?.model || '';
    }
    async function sync(preferred) {
        const v = ++version;
        const data = await api('');
        if (v !== version) return;
        const before = server.value;
        const firstLoad = !settings;
        settings = data;
        if (!app && firstLoad) {
            const { serverId, models } = preferences();
            if (settings.servers.some(s => s.id === serverId) && typeof models[serverId] === 'string') {
                preferred = { serverId, model: models[serverId] };
                override = serverId !== settings.effectiveCoding.serverId || preferred.model !== settings.effectiveCoding.model;
            }
        }
        const target = preferred || (override ? { serverId: before, model: selection()?.model } :
            app ? settings.application : settings.effectiveCoding);
        const preserve = !preferred && override && before === target.serverId && settings.servers.some(s => s.id === before);
        defaults();
        list();
        server.replaceChildren(new Option('Choose a server', ''), ...settings.servers.map(s => new Option(s.name, s.id)));
        server.value = target.serverId;
        void discover(target.model, preserve);
    }
    async function save(path, method, body, success) {
        if (saving) return;
        saving = true;
        message('Saving…');
        const controls = [...document.querySelectorAll('#ollama-picker button, #ollama-picker select, #ollama-picker input')].filter(c => !c.disabled);
        controls.forEach(c => c.disabled = true);
        try {
            const result = await api(path, method, body);
            const isServer = path.startsWith('/servers');
            if (isServer) edit(null);
            override = isServer && method !== 'DELETE';
            const next = override ? { serverId: result.id, model: suggestion(result.id) } : null;
            if (path === '/coding' && body && app) override = true;
            try {
                if (path === '/coding') localStorage.removeItem(memoryKey);
                localStorage.setItem('agctor-ollama-update', String(Date.now()));
            } catch { /* The server has already saved the settings. */ }
            await sync(next || (path === '/coding' && body ? body : null));
            message(result.warning || success, !!result.warning);
        } catch (e) { message(e.message, true); }
        finally {
            controls.forEach(c => c.disabled = false);
            saving = false;
        }
    }
    server.onchange = () => {
        override = !!server.value;
        message('');
        discover(suggestion(server.value));
        remember();
    };
    model.onchange = () => {
        override = true;
        toggleCustom();
        if (!custom.hidden) custom.focus();
        message('');
        remember();
    };
    custom.oninput = () => { override = true; remember(); };
    function setDefault(kind) {
        const choice = selection();
        if (!choice) return message('Choose a server and a model first.', true);
        save('/' + kind, 'PUT', choice, (kind === 'coding' ? 'Coding' : 'App') + ' default saved.');
    }
    if (app) app.onclick = () => setDefault('application');
    el('code').onclick = () => setDefault('coding');
    el('inherit').onclick = () => save('/coding', 'DELETE', null, 'Coding now follows the app default.');
    el('save').onclick = () => save(editing ? '/servers/' + editing : '/servers', editing ? 'PUT' : 'POST',
        { name: el('name').value.trim(), url: el('address').value.trim() }, 'Server saved.');
    el('cancel').onclick = () => edit(null);
    el('manager').addEventListener('keydown', e => {
        if (e.key === 'Enter' && e.target.tagName === 'INPUT') { e.preventDefault(); el('save').click(); }
    });
    function refresh() {
        if (!saving) sync().catch(e => message(e.message, true));
    }
    el('refresh').onclick = refresh;
    window.addEventListener('focus', refresh);
    window.addEventListener('storage', e => { if (e.key === 'agctor-ollama-update') refresh(); });
    setInterval(() => { if (!document.hidden && !el('manager').open) refresh(); }, 45000);
    window.ollamaPicker = { selection };
    refresh();
})();
