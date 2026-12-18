/**
 * code-graph.js — Client-side logic for the CodeGraph dashboard.
 * Provides Mermaid diagram fullscreen toggle and keyboard shortcuts.
 */

/**
 * Toggles fullscreen mode on the Mermaid diagram container.
 * Adds/removes the `mermaid-fullscreen` CSS class and updates the button label.
 */
function toggleMermaidFullscreen() {
    var container = document.getElementById('mermaid-diagram-container');
    if (!container) {
        // Fallback: try to find the container via the rendered SVG
        var svg = document.querySelector('.mermaid svg');
        if (svg) {
            container = svg.closest('div');
        }
    }
    if (!container) {
        console.warn('Mermaid diagram container not found.');
        return;
    }

    var btn = document.getElementById('btn-fullscreen');
    var isFullscreen = container.classList.toggle('mermaid-fullscreen');

    if (btn) {
        btn.textContent = isFullscreen ? '\u2715 Exit Fullscreen' : '\u26F6 Fullscreen';
    }
}

// Exit fullscreen on Escape key
document.addEventListener('keydown', function (e) {
    if (e.key === 'Escape') {
        var container = document.getElementById('mermaid-diagram-container');
        if (!container) {
            var svg = document.querySelector('.mermaid svg');
            if (svg) {
                container = svg.closest('div');
            }
        }
        if (container && container.classList.contains('mermaid-fullscreen')) {
            container.classList.remove('mermaid-fullscreen');
            var btn = document.getElementById('btn-fullscreen');
            if (btn) {
                btn.textContent = '\u26F6 Fullscreen';
            }
        }
    }
});

// Auto-inject fullscreen button into any diagram toolbar on DOMContentLoaded
// so the button appears even if the .cshtml template doesn't include it.
document.addEventListener('DOMContentLoaded', function () {
    var toolbar = document.querySelector('.mermaid-toolbar')
        || document.querySelector('[id*="diagram"] .toolbar')
        || document.querySelector('.diagram-header');
    if (toolbar && !document.getElementById('btn-fullscreen')) {
        var btn = document.createElement('button');
        btn.id = 'btn-fullscreen';
        btn.className = 'btn btn-sm btn-outline-secondary';
        btn.textContent = '\u26F6 Fullscreen';
        btn.title = 'Toggle fullscreen (Esc to exit)';
        btn.addEventListener('click', toggleMermaidFullscreen);
        toolbar.appendChild(btn);
    }
});
