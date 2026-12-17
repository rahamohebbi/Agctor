(() => {
    'use strict';
    const byId = id => document.getElementById(id);
    const root = document.documentElement;
    const sidebar = byId('mobile-nav-panel'), toggle = byId('mobile-nav-toggle');
    const mobile = matchMedia('(max-width: 1050px)');
    const projects = byId('pm-nav-toggle'), submenu = byId('pm-nav-menu');
    const theme = byId('agctor-theme-toggle');
    const save = (key, value) => { try { localStorage.setItem(key, value); } catch { /* Private browsing. */ } };
    const expanded = (button, open) => button.setAttribute('aria-expanded', String(open));

    function syncNavigation(open = false) {
        const drawer = mobile.matches && open;
        const compact = !mobile.matches && root.classList.contains('ui-compact');
        root.classList.toggle('ui-drawer', drawer);
        sidebar.inert = mobile.matches && !drawer;
        document.querySelector('.ui-topbar').inert = byId('main-content').inert = drawer;
        toggle.title = mobile.matches ? 'Open menu' : compact ? 'Expand sidebar' : 'Collapse sidebar';
        toggle.setAttribute('aria-label', toggle.title);
        expanded(toggle, mobile.matches ? drawer : !compact);
        expanded(projects, !compact && !submenu.hidden);
        if (drawer) byId('ui-close-nav').focus();
    }
    function closeDrawer() {
        syncNavigation();
        toggle.focus();
    }
    function compactSidebar(compact) {
        root.classList.toggle('ui-compact', compact);
        save('agctor-sidebar', compact ? 'compact' : 'expanded');
        syncNavigation();
    }
    toggle.onclick = () => mobile.matches ? syncNavigation(true) : compactSidebar(!root.classList.contains('ui-compact'));
    byId('ui-close-nav').onclick = document.querySelector('.ui-scrim').onclick = closeDrawer;
    mobile.addEventListener('change', () => syncNavigation());
    projects.onclick = () => {
        const show = projects.getAttribute('aria-expanded') !== 'true';
        if (!mobile.matches && root.classList.contains('ui-compact')) compactSidebar(false);
        submenu.hidden = !show;
        expanded(projects, show);
        if (show) projects.scrollIntoView({block:'nearest'});
    };
    syncNavigation();
    const current = sidebar.querySelector('[aria-current="page"]');
    if (current && current.offsetTop > sidebar.clientHeight - 80) current.scrollIntoView({block:'nearest'});

    theme.setAttribute('aria-pressed', String(root.classList.contains('dark')));
    theme.onclick = () => {
        const dark = root.classList.toggle('dark');
        theme.setAttribute('aria-pressed', String(dark));
        save('agctor-theme', dark ? 'dark' : 'light');
    };

    const search = byId('ui-search'), query = byId('ui-query'), find = byId('ui-find');
    const results = search.querySelector('nav');
    if (!/Mac|iPhone|iPad/.test(navigator.platform)) find.querySelector('kbd').textContent = 'Ctrl K';
    // Derive the switcher from the same routes as the sidebar, including collapsed links.
    const pages = [...sidebar.querySelectorAll('.ui-links a,.ui-api')].map(link => [
        (link.closest('#pm-nav-menu') ? 'Project memory / ' : '') + link.textContent.trim(), link.getAttribute('href')
    ]);
    pages.push(['Overview / Ollama', '/Dashboard#ollama-picker'], ['Overview / Coding sandbox', '/Dashboard#sandbox'],
        ['Scene Memory / Timeline','/Dashboard/SceneMemoryTimeline'], ['Scene Memory / Evaluation','/Dashboard/SceneMemoryEvaluation'],
        ['Scenarios / Video sequence','/Dashboard/ScenarioRun'], ['Project memory / Agent editor','/Dashboard/ProjectMemory/Agents/Edit']);
    function matchPages() {
        const words = query.value.trim().toLowerCase().split(/\s+/);
        results.replaceChildren();
        for (const [label, path] of pages) {
            if (!words.every(word => label.toLowerCase().includes(word))) continue;
            const link = document.createElement('a');
            link.href = path;
            link.textContent = label;
            if (path === '/swagger') { link.target = '_blank'; link.rel = 'noopener noreferrer'; }
            link.onclick = () => search.close();
            results.append(link);
        }
        results.scrollTop = 0;
        search.querySelector('p').hidden = results.childElementCount > 0;
    }
    find.onclick = () => {
        query.value = '';
        matchPages();
        search.showModal();
        query.focus();
    };
    query.oninput = matchPages;
    search.querySelector('button').onclick = () => search.close();
    search.onclick = e => { if (e.target === search) search.close(); };
    search.onkeydown = e => {
        if (e.target === query && e.key === 'Enter') results.firstElementChild?.click();
        if (!['ArrowDown','ArrowUp'].includes(e.key)) return;
        e.preventDefault();
        const next = e.key === 'ArrowDown';
        const item = e.target.closest('a');
        (item ? (next ? item.nextElementSibling : item.previousElementSibling) || query :
            next ? results.firstElementChild : results.lastElementChild)?.focus();
    };
    document.addEventListener('keydown', e => {
        if (e.defaultPrevented || e.isComposing) return;
        if (e.key === 'Escape' && root.classList.contains('ui-drawer')) closeDrawer();
        if (!(e.metaKey || e.ctrlKey) || e.key.toLowerCase() !== 'k' || e.altKey || e.shiftKey) return;
        if (e.target.closest?.('input,textarea,select,[contenteditable]') || document.querySelector('dialog[open]') || root.classList.contains('ui-drawer')) return;
        e.preventDefault();
        find.click();
    });
})();
