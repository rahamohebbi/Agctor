(() => {
    'use strict';
    const el = id => document.getElementById('sb-' + id);
    const form = el('form'), controls = el('controls'), provider = el('provider');
    const preset = el('preset'), image = el('image');
    const visual = el('visual-image'), visualButton = el('visual-check');
    const visualPanel = document.getElementById('sandbox-visual');
    let knownImages = [];
    function browserImage(settings) {
        return settings.visualImage || (knownImages.includes(settings.image) ? visual?.dataset.preset : settings.image);
    }
    function openVisual() {
        if (visualPanel && location.hash === '#sandbox-visual') {
            visualPanel.open = true;
            visualPanel.scrollIntoView?.({ block: 'nearest' });
        }
    }
    window.addEventListener('hashchange', openVisual);
    // A host still serving the previous Razor view only has manual checks.
    const micro = () => !!preset && provider.value === 'microsandbox';
    let providers = [], saved, runtime, release, operation, verified = false;
    function message(text, error = false) {
        el('message').textContent = text;
        el('message').dataset.error = String(error);
    }
    async function api(path = '', method = 'GET', body) {
        const response = await fetch('/api/sandbox' + path, {
            method, headers: { 'X-Agctor-Coding': '1', 'Content-Type': 'application/json' },
            body: body ? JSON.stringify(body) : undefined, keepalive: method === 'POST' && path.startsWith(setupPath)
        });
        if (response.status === 204) return;
        if (response.status === 404 && path.startsWith('/microsandbox'))
            throw Error('Restart the updated AGCTOR host to use Microsandbox setup.');
        const data = await response.json().catch(() => null);
        if (!response.ok || !data) throw Error(data?.error || 'Could not reach sandbox settings. Open Overview on localhost.');
        return data;
    }
    function step(id, state, text) {
        el(id).dataset.state = state;
        el(id).querySelector('small').textContent = text;
    }
    function resetProbe() {
        verified = false;
        el('cache').querySelector('span').textContent = 'Toolchain';
        step('cache', '', preset.value || 'Local image');
        step('probe', '', 'Pending');
    }
    function render() {
        const active = providers.find(p => p.id === provider.value);
        const setup = micro(), custom = !setup || !preset.value;
        el('current').textContent = providers.find(p => p.id === saved.provider)?.name || 'Disabled';
        el('options').hidden = !active;
        el('check').hidden = !active || setup;
        el('description').textContent = active?.description || 'Execution is blocked. Chat and file editing remain available.';
        for (const input of el('options').querySelectorAll('input')) input.disabled = !active;
        image.disabled = !active || !custom;
        if (!preset) return;
        el('start').hidden = !!active || !providers.some(p => p.id === 'microsandbox');
        el('save').hidden = !active && saved.provider === 'off';
        el('setup').hidden = !setup;
        el('preset-label').hidden = !setup || !preset.options.length;
        el('image-label').hidden = !active || !custom;
        el('manual').hidden = !custom;
        el('save').disabled = setup && !verified && (saved.provider !== provider.value || saved.image !== read().image);
        if (visual && visualButton) {
            const target = browserImage(read());
            const automatic = target === visual.dataset.preset;
            el('visual-note').textContent = automatic
                ? 'Visual QA uses Chromium and Node separately from your test toolchain.'
                : 'Visual QA uses ' + (target || 'the main image') + '. Test commands still use the main toolchain.';
            visual.placeholder = automatic ? 'Automatic · Chromium + Node' : 'Use main image';
            visualButton.disabled = setup && (!runtime || !!runtime.issue);
            visualButton.textContent = job?.active && job.request.visual ? 'Checking browser…' :
                setup && runtime?.canInstall ? 'Install & check browser' :
                setup && automatic ? 'Prepare browser' : 'Check browser';
            el('visual-plan').textContent = setup && automatic
                ? 'Download if missing and verify a sample screenshot. Recheck UI can also prepare the browser.'
                : 'Capture a sample with the cached image. No project files are used.';
        }
        if (!setup) return;
        if (job?.active || operation === 'setup' || operation === 'visual') {
            el('setup').dataset.ready = 'false';
            el('install').textContent = 'Setting up…';
            el('plan').textContent = 'You can leave this page. Setup continues in the background.';
            return;
        }
        el('setup').dataset.ready = String(verified);
        el('install').textContent = !runtime || runtime.issue ? 'Retry checks' :
            runtime.canInstall ? 'Install & verify' : verified ? 'Verify again' : 'Prepare & verify';
        el('plan').textContent = runtime?.issue || (!runtime ? (operation ? 'Checking this computer…' : 'Setup unavailable. Retry the checks to continue.') :
            (runtime.canInstall ? 'Install verified msb ' + release + ' and firmware for this account. ' : '') +
            (custom ? 'Use the local image. ' : 'Download the image if missing. ') +
            'Run a disposable VM with sample data only.');
    }
    function read() {
        if (provider.value === 'off') return { ...saved, provider: 'off' };
        return {
            provider: provider.value, image: micro() && preset.value || image.value.trim(), cpus: el('cpus').valueAsNumber,
            memoryMiB: el('memory').valueAsNumber, timeoutSeconds: el('timeout').valueAsNumber,
            tester: el('tester').checked, reviewer: el('reviewer').checked,
            visualImage: visual?.value.trim() || null
        };
    }
    function showRuntime() {
        step('runtime', runtime.issue ? 'error' : runtime.installed ? 'ok' : '',
            runtime.version || (runtime.canInstall ? 'Install v' + release : 'Unavailable'));
        render();
    }
    const setupPath = '/microsandbox/setup';
    const storageKey = 'agctor.microsandbox.setup';
    let job, timer, revision = 0;
    function remember(id) {
        try {
            if (id) sessionStorage.setItem(storageKey, id);
            else sessionStorage.removeItem(storageKey);
        } catch { /* The host also advertises active jobs to new tabs. */ }
    }
    function remembered() {
        try { return sessionStorage.getItem(storageKey); } catch { return null; }
    }
    function fill(settings) {
        provider.value = settings.provider;
        image.value = settings.image;
        if (visual) visual.value = settings.visualImage || '';
        el('cpus').value = settings.cpus;
        el('memory').value = settings.memoryMiB;
        el('timeout').value = settings.timeoutSeconds;
        el('tester').checked = settings.tester;
        el('reviewer').checked = settings.reviewer;
    }
    function toolchains(data, selected) {
        release = data.release;
        knownImages = data.toolchains.map(p => p.image);
        preset.replaceChildren(...data.toolchains.map(p => new Option(p.name, p.image)), new Option('Custom local image', ''));
        preset.value = selected;
    }
    function follow(data) {
        clearTimeout(timer);
        job = data.job;
        const { request, active, stage, status } = job;
        const settings = request.settings;
        remember(request.id);
        fill(settings);
        const mainPreset = request.visual ? data.toolchains.some(t => t.image === settings.image) : request.pull;
        toolchains(data, mainPreset ? settings.image : '');
        const target = request.visual ? browserImage(settings) : settings.image;
        if (request.visual && visualPanel) visualPanel.open = true;
        runtime = job.runtime;
        const passed = status === 'completed';
        verified = passed && !request.visual;
        controls.disabled = active;
        el('cancel').hidden = !active;
        el('cancel').disabled = status === 'cancelling';
        step('runtime', runtime?.installed && !runtime.issue ? 'ok' : '', runtime?.version || 'Pending');
        step('cache', stage === 'probe' ? 'ok' : '', stage !== 'probe' ? target :
            !request.pull ? 'Local image' : job.cached ? 'Already cached' : 'Downloaded');
        step('probe', passed ? 'ok' : '', passed ? 'Passed · removed' : 'Pending');
        el('cache').querySelector('span').textContent = request.visual ? 'Browser' : 'Toolchain';
        const current = stage === 'waiting' ? 'runtime' : stage;
        if (active) {
            const label = { waiting: 'Queued', runtime: request.install ? 'Installing…' : 'Checking…',
                cache: 'Preparing…', probe: 'Starting…' };
            step(current, 'busy', status === 'cancelling' ? 'Stopping…' : label[stage]);
            message(status === 'cancelling' ? 'Stopping setup…' : {
                waiting: 'Waiting for the current sandbox job to finish…',
                runtime: request.install ? 'Installing and verifying Microsandbox…' : 'Checking the runtime…',
                cache: 'Preparing ' + target + '. The first download can take several minutes.',
                probe: 'Checking a disposable VM with a sample file…'
            }[stage]);
            timer = setTimeout(refresh, 1200);
        } else if (passed && request.visual) {
            const next = settings.provider !== saved.provider || settings.image !== saved.image
                ? 'Prepare your test toolchain and save settings to enable it.'
                : (settings.visualImage || null) !== (saved.visualImage || null)
                    ? 'Save your new browser image before rechecking.' : 'Return to Coding and choose Recheck UI.';
            message('Browser verified with a sample screenshot. ' + next);
        } else if (verified) {
            message(Object.keys(settings).some(key => settings[key] !== saved[key]) ?
                'Ready. Save settings to enable this sandbox.' : 'Sample check passed. Project files were excluded.');
        } else {
            const failed = status === 'failed';
            step(current, failed ? 'error' : '', failed ? 'Check failed' : 'Cancelled');
            message(job.error || 'Setup stopped. Completed downloads are kept for retry.', failed);
        }
        render();
    }
    async function refresh(cancel = false) {
        if (!job?.active) return;
        clearTimeout(timer);
        const ticket = ++revision;
        if (cancel) el('cancel').disabled = true;
        try {
            const data = cancel ? await api(setupPath + '/' + job.request.id + '/cancel', 'POST') : await api(setupPath);
            if (ticket !== revision) return;
            if (data.job) return follow(data);
            // A host restart drops in-memory jobs. Never automatically repeat setup.
            job = null;
            remember(null);
            controls.disabled = false;
            el('cancel').hidden = true;
            runtime = null;
            resetProbe();
            step('runtime', '', 'Stopped');
            render();
            message('Setup is no longer running. Retry the checks to continue.', true);
        } catch {
            if (ticket !== revision) return;
            message(cancel ? 'Could not confirm cancellation. Checking status…' : 'Reconnecting to sandbox setup…', true);
            timer = setTimeout(refresh, 2500);
        }
    }
    function resume() {
        if (!document.hidden && job?.active) refresh();
    }
    window.addEventListener('pageshow', resume);
    document.addEventListener('visibilitychange', resume);
    async function perform(action) {
        if (operation || job?.active) return;
        if (action !== 'detect' && !form.checkValidity()) {
            el('options').querySelector('details').open = true;
            form.reportValidity();
            return;
        }
        operation = action;
        controls.disabled = true;
        if (preset) el('cancel').hidden = true;
        const settings = read();
        let stage;
        try {
            if (action === 'detect') {
                runtime = null;
                stage = 'runtime';
                step(stage, 'busy', 'Checking…');
                message('');
                render();
                const data = await api('/microsandbox');
                if (data.job) return follow(data);
                runtime = data.runtime;
                toolchains(data, data.toolchains.some(p => p.image === settings.image) ? settings.image : '');
                resetProbe();
                showRuntime();
                return;
            }
            if (action === 'save') {
                message('Saving…');
                saved = await api('', 'PUT', settings);
                remember(null);
                message(saved.provider === 'off' ? 'Sandbox execution disabled.' : 'Settings saved. Each run requires approval.');
                return;
            }
            if (action === 'setup' || action === 'visual' && micro()) {
                resetProbe();
                const request = { id: crypto.randomUUID(), settings, install: runtime.canInstall,
                    visual: action === 'visual', pull: action === 'visual' ? browserImage(settings) === visual.dataset.preset : !!preset.value };
                remember(request.id);
                render();
                message('Starting setup…');
                const data = await api(setupPath, 'POST', request);
                operation = null;
                return follow(data);
            }
            message('Checking with a sample file…');
            await api(action === 'visual' ? '/check?visual=true' : '/check', 'POST', settings);
            message('Sample check passed. Project files were excluded.');
        } catch (error) {
            if (action === 'setup' || action === 'visual' && micro()) {
                // The response may have been lost after the server accepted the request.
                const progress = await api(setupPath).catch(() => null);
                if (progress?.job && (progress.job.active || progress.job.request.id === remembered())) {
                    operation = null;
                    return follow(progress);
                }
            }
            if (stage) step(stage, 'error', 'Check failed');
            message(error.message, true);
        } finally {
            operation = null;
            controls.disabled = !!job?.active;
            render();
        }
    }
    function selectProvider() {
        remember(null);
        verified = false;
        if (preset) preset.value = '';
        render();
        if (micro()) perform('detect');
        else message('Unsaved settings');
    }
    form.noValidate = true;
    form.onsubmit = event => {
        event.preventDefault();
        if (!el('save').disabled && !el('save').hidden) perform('save');
    };
    if (preset) {
        el('start').onclick = () => { provider.value = 'microsandbox'; selectProvider(); };
        el('install').onclick = () => perform(!runtime || runtime.issue ? 'detect' : 'setup');
        el('cancel').onclick = () => refresh(true);
    }
    el('check').onclick = () => perform('check');
    if (visualButton) visualButton.onclick = () => perform('visual');
    form.oninput = event => {
        if (event.target === provider && preset) return;
        remember(null);
        if (micro() && event.target.type !== 'checkbox' && (event.target !== visual || job?.request.visual)) resetProbe();
        render();
        message('Unsaved settings');
    };
    provider.onchange = selectProvider;
    api().then(data => {
        providers = data.providers;
        saved = data.settings;
        knownImages = (data.progress?.toolchains || []).map(t => t.image);
        provider.add(new Option('Disabled', 'off'));
        for (const p of providers) provider.add(new Option(p.name, p.id));
        const latest = data.progress?.job;
        if (preset && latest && (latest.active || latest.request.id === remembered())) {
            follow(data.progress);
            openVisual();
            return;
        }
        fill(saved);
        controls.disabled = false;
        render();
        openVisual();
        if (micro()) perform('detect');
        if (data.error) message(data.error, true);
    }).catch(e => { el('current').textContent = 'Unavailable'; message(e.message, true); });
})();
