// One window per model call. Retained chat text is only part of the next prompt.
'use strict';
window.createCodingContext = function ({ el, goal, mode, getHome, getProjects, photoCount }) {
    const part = key => el('context-' + key);
    const button = el('context'), panel = part('panel');
    if (!button || !panel) return;
    const bars = panel.querySelectorAll('.cc-context-track i');
    const number = new Intl.NumberFormat();
    const fmt = n => number.format(n);
    const turns = new Map();
    function close() {
        panel.hidden = true;
        button.setAttribute('aria-expanded', 'false');
    }
    function refresh() {
        const home = getHome();
        if (!home?.contextWindow) return;
        button.hidden = false;
        const recent = Array.from(turns.values()).reverse();
        const selected = getProjects();
        const attached = t => t.projects.every(name => selected.includes(name));
        const last = recent.find(t => t.usage && attached(t));
        const usage = last?.usage;
        const limit = usage?.window || home.contextWindow;
        const eligible = recent.slice(0, home.historyLookback || home.historyLimit).filter(t => t.complete && attached(t));
        const count = Math.min(eligible.length, home.historyLimit);
        const history = Math.min(home.historyBudget || Infinity, eligible.slice(0, count)
            .reduce((n, t, i) => n + (i ? t.tokens.older : t.tokens.latest) + 1, 0));
        const draft = Math.ceil(new Blob([goal.value.trim()]).size / 4);
        const next = history + draft;
        const input = usage?.promptTokens ?? next;
        const output = usage?.outputTokens ?? 0;
        const used = input + output;
        const percent = Math.min(100, 100 * used / limit);
        const approximate = usage ? usage.estimated : used > 0;
        const share = (approximate ? '≈' : '') + (percent > 0 && percent < 1 ? '<1' : Math.round(percent)) + '%';
        button.dataset.level = percent >= 90 ? 'full' : percent >= 75 ? 'high' : 'normal';
        part('arc').style.strokeDashoffset = String(100 - percent);
        if (part('output')) {
            const start = Math.min(percent, input * 100 / limit);
            part('output').style.strokeDasharray = (percent - start) + ' 100';
            part('output').style.strokeDashoffset = String(-start);
        }
        part('percent').textContent = share;
        button.title = 'Context window · ' + share + ' used · ' + (usage ? 'Last model request' : 'Chat text only');
        button.setAttribute('aria-label', button.title);
        if (panel.hidden) return;
        part('share').textContent = share;
        part('caption').textContent = usage ? 'Last request · ' + usage.agent + ' · ' + last.model :
            recent.length ? 'Chat text only · No recorded usage' : 'Chat text only · New chat';
        part('caption').title = part('caption').textContent;
        bars[0].style.width = Math.min(100, input * 100 / limit) + '%';
        bars[1].style.width = Math.min(output, Math.max(0, limit - input)) * 100 / limit + '%';
        part('count').textContent = (approximate ? '≈' : '') + fmt(used) + ' / ' + fmt(limit) + ' tokens';
        part('left').textContent = fmt(Math.max(0, limit - used)) + ' free';
        part('breakdown').hidden = !usage;
        part('in').textContent = fmt(input);
        part('out').textContent = fmt(output);
        if (part('recall')) {
            const data = last?.recall;
            part('recall').hidden = !data;
            part('recall').textContent = data ? (usage.agent === 'Vision' ? 'Chat agents · ' : '') +
                data.count + ' of ' + data.eligible + ' earlier turns selected · ≈' + fmt(data.tokens) + ' tokens' +
                (data.relevant ? ' · ' + data.relevant + ' by relevance' : '') : '';
        }
        if (part('map')) part('map').hidden = !turns.size || !window.createCodingMemory;
        const tests = ['test', 'unit', 'integration', 'draft', 'git'].includes(mode.value);
        part('estimate').textContent = tests ? 'No model call' : (next ? '≈' : '') + fmt(next) + ' tokens';
        part('history').textContent = mode.value === 'git' ? 'Git uses only the primary project. Changes require approval.' : tests ? 'Test commands require sandbox approval.' :
            (count < eligible.length ? 'Up to ' + count + ' of ' + eligible.length + ' eligible turns' :
                count + (count === 1 ? ' earlier turn' : ' earlier turns')) +
            (draft ? ' + draft' : '') + (photoCount() ? ' · Images excluded' : '');
        part('note').hidden = tests;
        part('note').textContent = 'Estimate based on recent text. Relevance, code and instructions can change the final input.';
    }
    button.onclick = () => {
        if (!panel.hidden) return close();
        panel.hidden = false;
        button.setAttribute('aria-expanded', 'true');
        refresh();
    };
    function dismiss(event) {
        if (!panel.hidden && !panel.contains(event.target) && !button.contains(event.target)) close();
    }
    document.addEventListener('pointerdown', dismiss);
    document.addEventListener('focusin', dismiss);
    document.addEventListener('keydown', event => {
        if (event.key !== 'Escape' || panel.hidden) return;
        close();
        button.focus();
    });
    goal.addEventListener('input', refresh);
    mode.addEventListener('change', refresh);
    return {
        refresh,
        record(run) {
            const s = run.state;
            turns.set(run.id, { usage: s.usage, recall: s.recall, model: s.input.model, projects: s.input.projects || [s.input.project],
                complete: run.isTerminal && !!s.historyTokens, tokens: s.historyTokens });
        },
        reset() { turns.clear(); close(); }
    };
};
