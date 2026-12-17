// One draft per open conversation. Only the current message's images go to Ollama.
'use strict';
window.createCodingPhotos = function ({ el, api, button, make, error, controls }) {
    const input = el('photo-input'), tray = el('photos'), status = el('photo-status');
    const work = el('form').closest('.cc-work'), goal = el('goal'), mode = el('mode');
    const dialog = el('photo-dialog'), large = el('photo-large');
    const photos = [];
    let check, preparing = Promise.resolve();
    const canUse = () => ['auto', 'ask', 'edit', 'review'].includes(mode.value);
    const current = () => JSON.stringify(window.ollamaPicker.selection());
    function ready() {
        return !photos.length || (canUse() && check?.supported === true && check.key === current() &&
            photos.every(p => !!p.url));
    }
    function render() {
        tray.hidden = status.hidden = !photos.length;
        goal.required = !photos.length;
        el('add-photo').disabled = photos.length >= 4;
        tray.replaceChildren();
        for (const photo of photos) {
            const card = make('div', '', 'cc-photo');
            card.append(photo.url ? preview(photo.url, photo.name) : make('span', 'Preparing…'));
            const remove = button('×', () => {
                photos.splice(photos.indexOf(photo), 1);
                error('');
                refresh();
                goal.focus();
            });
            remove.className = 'cc-remove-photo';
            remove.setAttribute('aria-label', 'Remove ' + photo.name);
            card.append(remove);
            tray.append(card);
        }
        status.classList.toggle('cc-danger', !canUse() || !!check?.warning);
        status.textContent = !canUse() ? 'Photos require Auto, Ask only, Edit or Review. Switch modes or remove the photos.' :
            check?.warning || (!check ? 'Choose a model to send photos.' : !check.supported ? 'Checking photo support…' :
                'Vision supported · ' + photos.length + ' of 4 photos');
        if (canUse() && check?.warning) {
            const change = button('Change model', () => el('model').click());
            change.className = '';
            status.append(change);
            if (check.supported == null) {
                const retry = button('Retry', () => { check = null; refresh(); });
                retry.className = '';
                status.append(retry);
            }
        }
        controls();
    }
    function refresh() {
        const choice = window.ollamaPicker.selection();
        if (!photos.length || !choice || !canUse()) {
            check = null;
            render();
            return;
        }
        const key = current();
        if (check?.key === key) { render(); return; }
        const pending = check = { key };
        render();
        api('/vision', choice).then(result => {
            if (pending !== check) return;
            pending.supported = result.supported;
            pending.warning = result.warning || (result.supported ? '' : 'Could not verify photo support.');
            render();
        }).catch(() => {
            if (pending !== check) return;
            pending.warning = 'Could not check this model. Choose a vision model or remove the photos.';
            render();
        });
    }
    function preview(url, name) {
        const img = make('img', '');
        img.src = url;
        img.alt = name;
        img.draggable = false;
        const open = button('', () => {
            large.src = url;
            large.alt = name;
            dialog.showModal();
        });
        open.className = 'cc-preview';
        open.title = 'Preview ' + name;
        open.append(img);
        return open;
    }
    el('photo-close').onclick = () => dialog.close();
    dialog.onclose = () => large.removeAttribute('src');

    // Render locally before upload to cap image size, handle orientation and discard metadata.
    async function prepare(file) {
        const bitmap = await createImageBitmap(file);
        try {
            const ratio = Math.min(1, 1920 / Math.max(bitmap.width, bitmap.height));
            const canvas = document.createElement('canvas');
            canvas.width = Math.max(1, Math.round(bitmap.width * ratio));
            canvas.height = Math.max(1, Math.round(bitmap.height * ratio));
            const ctx = canvas.getContext('2d');
            ctx.fillStyle = '#fff';
            ctx.fillRect(0, 0, canvas.width, canvas.height);
            ctx.drawImage(bitmap, 0, 0, canvas.width, canvas.height);
            const encode = (type, quality) => new Promise(resolve => canvas.toBlob(resolve, type, quality));
            const limit = 2 * 1024 * 1024;
            let blob = file.type === 'image/png' ? await encode('image/png') : null;
            if (!blob || blob.size > limit) blob = await encode('image/jpeg', 0.9);
            if (!blob || blob.size > limit) blob = await encode('image/jpeg', 0.72);
            if (!blob || blob.size > limit) throw new Error('Photo too large');
            return await new Promise((resolve, reject) => {
                const reader = new FileReader();
                reader.onload = () => resolve(reader.result);
                reader.onerror = reject;
                reader.readAsDataURL(blob);
            });
        } finally { bitmap.close(); }
    }
    function attach(files) {
        if (!files.length) return;
        error('');
        goal.focus();
        for (const file of files) {
            if (photos.length === 4) { error('Attach up to four photos per message.'); break; }
            if (!['image/jpeg', 'image/png', 'image/webp'].includes(file.type) || !file.size || file.size > 20 * 1024 * 1024) {
                error('Choose JPG, PNG or WebP photos up to 20 MB each.');
                continue;
            }
            const photo = { id: crypto.randomUUID(), name: file.name || 'Pasted photo' };
            photos.push(photo);
            // Decode one at a time and ignore completions from a discarded draft.
            preparing = preparing.then(async () => {
                if (!photos.includes(photo)) return;
                try { photo.url = await prepare(file); }
                catch {
                    if (!photos.includes(photo)) return;
                    photos.splice(photos.indexOf(photo), 1);
                    error('Could not prepare ' + photo.name + '. Try a smaller JPG or PNG.');
                }
                if (photos.includes(photo) || !photo.url) refresh();
            });
        }
        refresh();
    }
    el('add-photo').onclick = () => input.click();
    input.onchange = () => { attach(Array.from(input.files)); input.value = ''; };
    document.addEventListener('paste', e => {
        if (e.defaultPrevented || e.target.closest?.('input, [contenteditable=true], dialog') ||
            (e.target !== document.body && !work.contains(e.target))) return;
        const files = Array.from(e.clipboardData?.files || []).filter(f => f.type.startsWith('image/'));
        if (!files.length) return;
        e.preventDefault();
        attach(files);
    });
    work.addEventListener('dragover', e => {
        if (!e.dataTransfer.types.includes('Files')) return;
        e.preventDefault();
        e.dataTransfer.dropEffect = 'copy';
        work.classList.add('cc-drop');
    });
    work.addEventListener('dragleave', e => {
        if (!work.contains(e.relatedTarget)) work.classList.remove('cc-drop');
    });
    work.addEventListener('drop', e => {
        work.classList.remove('cc-drop');
        if (!e.dataTransfer.files.length) return;
        e.preventDefault();
        attach(Array.from(e.dataTransfer.files));
    });
    mode.addEventListener('change', refresh);
    function history(runId, count) {
        const details = make('details', '');
        details.append(make('summary', count + (count === 1 ? ' photo' : ' photos')));
        const grid = make('div', '', 'cc-photos');
        details.append(grid);
        details.ontoggle = async () => {
            if (!details.open || grid.childElementCount) return;
            grid.textContent = 'Loading photos…';
            try {
                const data = await api('/runs/' + runId + '/photos');
                grid.replaceChildren(...data.map((base64, i) =>
                    preview('data:image/' + (base64.startsWith('iVBOR') ? 'png' : 'jpeg') + ';base64,' + base64, 'Photo ' + (i + 1))));
            } catch { grid.textContent = 'Photos unavailable. Reopen to retry.'; }
        };
        return details;
    }
    return {
        ready, history, refresh, preview, attach,
        get count() { return photos.length; },
        snapshot: () => photos.slice(),
        remove(items = photos.slice()) {
            for (const item of items) if (photos.includes(item)) photos.splice(photos.indexOf(item), 1);
            refresh();
        }
    };
};
