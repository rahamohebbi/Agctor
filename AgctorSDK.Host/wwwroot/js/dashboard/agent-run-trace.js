// A read-only view of recorded messages. An active lease is not a response.
(function (global) {
    'use strict';

    const isModel = (r, side) => r[side + 'Kind'] === 'llm';
    const endpoint = (r, side) => {
        const name = r[side], model = r[side + 'Detail'];
        return isModel(r, side) && model && !name.endsWith(' · ' + model) ? name + ' · ' + model : name;
    };
    function describe(event, requests) {
        const r = event.route;
        const routed = !!(r?.from && r.to && r.from !== r.to && r.outcome !== 'reported');
        const start = r?.exchangeId && requests.get(r.exchangeId);
        const reply = start && r.from === start.route.to && r.to === start.route.from;
        if (r?.exchangeId && r.outcome === 'started') requests.set(r.exchangeId, event);
        if (reply) requests.delete(r.exchangeId);
        const ms = r?.durationMs ?? (reply ? Date.parse(event.at) - Date.parse(start.at) : null);
        const elapsed = ms == null || !Number.isFinite(ms) || ms < 0 ? '' :
            ms < 1000 ? ms + ' ms' : (ms / 1000).toFixed(2) + ' s';
        const outcome = r?.outcome;
        const failed = outcome === 'failed' || outcome === 'cancelled' || event.kind === 'failed';
        const inbound = !!reply || outcome === 'completed' || !!(r && isModel(r, 'from'));
        const phase = r?.phase || r?.operation || event.kind;
        const direction = failed ? outcome === 'cancelled' ? 'Cancelled' : 'Failed' :
            !routed ? 'Event' : inbound ? 'Reply' : outcome === 'started' ? 'Request' : 'Message';
        return {
            event, sequence: event.sequence, routed, elapsed, phase, direction,
            from: routed ? endpoint(r, 'from') : event.agent, to: routed ? endpoint(r, 'to') : '',
            detail: r?.brief || event.message || r?.operation || phase,
            tone: failed ? 'error' : inbound ? 'reply' : routed && isModel(r, 'to') ? 'model' : 'send'
        };
    }

    // Consume the cursor once, even when the first live poll overlaps a previous page.
    function collect(events, stream) {
        const added = [];
        for (const event of events) {
            if (event.sequence <= stream.cursor) continue;
            stream.cursor = event.sequence;
            added.push(describe(event, stream.requests));
        }
        return added;
    }

    function create(root, replay, stop) {
        const panel = document.createElement('section');
        panel.className = 'arg-trace';
        panel.setAttribute('aria-label', 'Agent messages');
        panel.innerHTML = `
            <div class="arg-transit">
                <div class="arg-stations">
                    <strong class="arg-source"></strong>
                    <span class="arg-wire" aria-hidden="true"><i></i></span>
                    <strong class="arg-destination"></strong>
                </div>
                <div class="arg-description"><b></b><span></span></div>
            </div>
            <div class="arg-trace-tools">
                <strong>Message trace</strong>
                <span class="arg-count"></span>
                <button type="button" class="arg-replay">Replay</button>
                <button type="button" class="arg-motion"></button>
            </div>
            <ol class="arg-history" aria-label="Recorded messages, newest first"></ol>`;
        root.querySelector('.arg-viewport').before(panel.querySelector('.arg-transit'));
        root.querySelector('.arg-legend').after(panel);
        const get = selector => root.querySelector(selector);
        const transit = get('.arg-transit'), history = get('.arg-history'), motion = get('.arg-motion');
        const source = get('.arg-source'), target = get('.arg-destination'), detail = get('.arg-description span');
        const label = get('.arg-description b'), button = get('.arg-replay'), count = get('.arg-count');
        const media = global.matchMedia?.('(prefers-reduced-motion: reduce)');
        let paused = !!media?.matches;
        let stream, rows, calls, last, highlighted, selected;
        function show(row, mode) {
            if (!row || (row === selected && transit.dataset.mode === mode)) return;
            selected = row;
            transit.hidden = false;
            transit.dataset.mode = mode;
            transit.dataset.tone = row.tone;
            source.title = source.textContent = row.from;
            target.title = target.textContent = row.to;
            label.textContent = [mode, row.direction, row.elapsed].filter(Boolean).join(' · ');
            detail.title = detail.textContent = row.detail;
            highlighted?.removeAttribute('aria-current');
            highlighted = row.element;
            highlighted?.setAttribute('aria-current', 'step');
        }
        function reset() {
            stream = { cursor: -1, requests: new Map() };
            calls = 0;
            rows = [];
            last = selected = highlighted = null;
            history.replaceChildren();
            transit.hidden = panel.hidden = true;
        }
        function setMotion(value) {
            paused = value;
            root.classList.toggle('arg-still', paused);
            motion.textContent = paused ? 'Enable motion' : 'Pause motion';
            motion.setAttribute('aria-pressed', String(paused));
            if (paused) { stop(); show(last, 'Latest'); }
        }
        reset();
        setMotion(paused);
        motion.onclick = () => setMotion(!paused);
        const onPreference = () => setMotion(media.matches);
        media?.addEventListener?.('change', onPreference);

        function play(list) {
            if (!list.length) return;
            if (paused) return show(list.at(-1), 'Selected');
            replay(list);
        }
        button.onclick = () => play(rows.slice(-12));
        function part(tag, text) {
            const node = document.createElement(tag);
            node.textContent = text;
            return node;
        }
        function add(events, replace) {
            if (replace) reset();
            const entries = collect(events, stream);
            if (!entries.length) return [];
            const items = document.createDocumentFragment();
            for (const row of entries) {
                const { event, routed } = row;
                const r = event.route;
                const item = part('li', '');
                const line = row.element = part(routed ? 'button' : 'div', '');
                line.dataset.tone = row.tone;
                const time = new Date(event.at);
                const stamp = Number.isFinite(+time) ? time.toTimeString().slice(0, 8) : '';
                const route = routed ? row.from + ' → ' + row.to : row.from;
                const action = [row.phase, row.detail].filter(Boolean).join(' · ');
                line.title = [route, action, r?.exchangeId, routed ? 'Select to inspect this message' : ''].filter(Boolean).join('\n');
                line.append(part('time', stamp), part('b', row.direction), part('strong', route),
                    part('span', action), part('small', row.elapsed));
                if (routed) {
                    if (isModel(r, 'to') && r.outcome === 'started') calls++;
                    line.type = 'button';
                    line.onclick = () => play([row]);
                    rows.push(row);
                    last = row;
                }
                item.append(line);
                items.prepend(item);
            }
            history.prepend(items);
            panel.hidden = false;
            count.textContent = rows.length + ' routed · ' + calls + (calls === 1 ? ' model call' : ' model calls');
            button.disabled = !rows.length;
            button.title = 'Replay the last ' + Math.min(rows.length, 12) + ' messages in order';
            if (replace || paused || !selected) show(last, 'Latest');
            return entries;
        }
        return {
            add, show, get paused() { return paused; },
            latest() { show(last, 'Latest'); },
            destroy() { media?.removeEventListener?.('change', onPreference); }
        };
    }
    global.AgctorRunTrace = { create, collect };
})(typeof window === 'undefined' ? globalThis : window);
