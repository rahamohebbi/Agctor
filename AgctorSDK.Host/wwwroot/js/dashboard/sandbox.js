(() => {
    'use strict';
    const el = id => document.getElementById('sb-' + id);
    const form = el('form'), controls = el('controls'), provider = el('provider');
    let providers = [], saved, busy = false;
    const message = (text, error = false) => {
        el('message').textContent = text;
        el('message').dataset.error = String(error);
    };
    async function api(method, settings) {
        const response = await fetch('/api/sandbox' + (method === 'POST' ? '/check' : ''), {
            method, headers: { 'X-Agctor-Coding': '1', 'Content-Type': 'application/json' },
            body: settings ? JSON.stringify(settings) : undefined
        });
        if (response.status === 204) return;
        const data = await response.json().catch(() => null);
        if (!response.ok || !data) throw Error(data?.error || 'Could not reach sandbox settings. Open Overview on localhost.');
        return data;
    }
    function render() {
        const active = providers.find(p => p.id === provider.value);
        el('current').textContent = providers.find(p => p.id === saved.provider)?.name || 'Disabled';
        el('options').hidden = el('check').hidden = el('image').disabled = !active;
        el('description').textContent = active?.description || 'Execution is blocked. Chat and file editing remain available.';
        for (const input of el('options').querySelectorAll('input')) input.disabled = !active;
    }
    function read() {
        if (provider.value === 'off') return { ...saved, provider: 'off' };
        return {
            provider: provider.value, image: el('image').value.trim(), cpus: el('cpus').valueAsNumber,
            memoryMiB: el('memory').valueAsNumber, timeoutSeconds: el('timeout').valueAsNumber,
            tester: el('tester').checked, reviewer: el('reviewer').checked
        };
    }
    async function perform(check) {
        if (busy) return;
        if (!form.checkValidity()) {
            el('options').querySelector('details').open = true;
            form.reportValidity();
            return;
        }
        const settings = read();
        busy = controls.disabled = true;
        message(check ? 'Checking with a sample file…' : 'Saving…');
        try {
            if (check) {
                await api('POST', settings);
                message('Sample check passed. Project files were excluded.');
            } else {
                saved = await api('PUT', settings);
                render();
                message(saved.provider === 'off' ? 'Sandbox execution disabled.' : 'Settings saved. Each run requires approval.');
            }
        } catch (e) { message(e.message, true); }
        finally { busy = controls.disabled = false; }
    }
    form.noValidate = true;
    form.onsubmit = event => { event.preventDefault(); perform(false); };
    el('check').onclick = () => perform(true);
    form.oninput = () => { render(); message('Unsaved settings'); };
    provider.onchange = render;
    api('GET').then(data => {
        providers = data.providers;
        saved = data.settings;
        provider.add(new Option('Disabled', 'off'));
        for (const p of providers) provider.add(new Option(p.name, p.id));
        provider.value = saved.provider;
        el('image').value = saved.image;
        el('cpus').value = saved.cpus;
        el('memory').value = saved.memoryMiB;
        el('timeout').value = saved.timeoutSeconds;
        el('tester').checked = saved.tester;
        el('reviewer').checked = saved.reviewer;
        render();
        controls.disabled = false;
        if (data.error) message(data.error, true);
    }).catch(e => { el('current').textContent = 'Unavailable'; message(e.message, true); });
})();
