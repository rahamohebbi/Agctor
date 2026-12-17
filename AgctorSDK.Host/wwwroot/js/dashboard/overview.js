(() => {
    const el = key => document.getElementById('ov-' + key);
    const content = document.getElementById('overview-content');
    function append(parent, tag, value) {
        const item = document.createElement(tag);
        item.textContent = value ?? '—';
        parent.append(item);
    }
    function facts(id, data) {
        const list = el(id);
        list.replaceChildren();
        for (const [name, value] of Object.entries(data)) {
            if (value == null) continue;
            append(list, 'dt', name);
            append(list, 'dd', value);
        }
    }
    function catalog(key, items) {
        const list = el('list-' + key);
        el(key).textContent = list.previousElementSibling.querySelector('span').textContent = items.length;
        list.replaceChildren();
        for (const item of items) append(list, 'span', item);
        if (!items.length) append(list, 'p', 'None registered');
    }
    async function load() {
        el('retry').hidden = content.hidden = true;
        el('status').textContent = 'Loading configuration…';
        try {
            const response = await fetch('/api/Config');
            if (!response.ok) throw Error();
            const config = await response.json();
            const runtime = config.runtime || {}, bg = config.backgroundServices || {};
            el('runtime').textContent = runtime.name?.replace(/ActorRuntime$/, '') || runtime.name || '—';
            catalog('agents', Object.keys(config.agentTypes || {}));
            catalog('tools', (config.tools || []).map(t => t.id));
            catalog('scenarios', Object.keys(config.scenarios || {}));
            facts('actor', { Name: runtime.name, 'Proto host': runtime.protoHost, 'Proto port': runtime.protoPort });
            facts('mcp', { Host: config.mcp?.host, Port: config.mcp?.port });
            const seconds = value => value == null ? null : value + 's';
            facts('services', { 'Generated code root': config.generatedCodeRoot,
                TaskScoper: seconds(bg.taskScoperScanIntervalSeconds), TaskFlow: seconds(bg.taskFlowIntervalSeconds) });
            content.hidden = false;
            el('status').textContent = '';
        } catch {
            el('status').textContent = 'Could not load the host configuration.';
            el('retry').hidden = false;
        }
    }
    el('retry').onclick = load;
    load();
})();
