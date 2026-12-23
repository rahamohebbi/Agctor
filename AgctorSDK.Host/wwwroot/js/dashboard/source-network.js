// Deterministic, bounded layout. Relax springs along the actual file links, and
// separate nearby nodes using a spatial grid instead of comparing all file pairs.
export async function arrange(nodes, signal) {
    const spread = Math.sqrt(nodes.length) * 10;
    const golden = Math.PI * (3 - Math.sqrt(5));
    // Seed nearby folders together, then let the links pull across folder boundaries.
    const folders = new Map();
    for (const n of nodes) {
        const folder = n.path.substring(0, n.path.lastIndexOf('/'));
        if (!folders.has(folder)) folders.set(folder, []);
        folders.get(folder).push(n);
    }
    const groups = [...folders.values()].sort((a, b) => b.length - a.length);
    let placed = 0;
    for (const [i, group] of groups.entries()) {
        const r = Math.sqrt(placed) * 13;
        for (const [j, n] of group.entries()) {
            n.x = r * Math.cos(i * golden) + 13 * Math.sqrt(j) * Math.cos(j * golden);
            n.y = r * Math.sin(i * golden) + 13 * Math.sqrt(j) * Math.sin(j * golden);
            n.anchorX = n.x;
            n.anchorY = n.y;
        }
        placed += group.length;
    }
    let start = performance.now();
    const rounds = nodes.length > 3000 ? 40 : 76;
    for (let i = 0; i < rounds; i++) {
        const grid = new Map();
        for (const n of nodes) {
            const key = Math.floor(n.x / 40) + 10000 * Math.floor(n.y / 40);
            n.dx = (n.anchorX - n.x) * .018 - n.x * .006;
            n.dy = (n.anchorY - n.y) * .018 - n.y * .006;
            for (let a = -1; a <= 1; a++) {
                for (let b = -1; b <= 1; b++) {
                    const nearby = grid.get(key + a + b * 10000);
                    if (!nearby) continue;
                    for (const other of nearby) {
                        const x = n.x - other.x, y = n.y - other.y, d2 = x * x + y * y;
                        if (d2 >= 1600) continue;
                        const repel = (1 - d2 / 1600) * 58 / (d2 + 1);
                        n.dx += x * repel;
                        n.dy += y * repel;
                        other.dx -= x * repel;
                        other.dy -= y * repel;
                    }
                }
            }
            if (!grid.has(key)) grid.set(key, []);
            grid.get(key).push(n);
            // Bound the work for hubs. Each leaf still pulls towards the shared hub.
            const pull = .036 / Math.min(n.links.length, 64);
            for (let j = 0; j < Math.min(n.links.length, 64); j++) {
                const other = nodes[n.links[j]];
                n.dx += (other.x - n.x) * pull;
                n.dy += (other.y - n.y) * pull;
            }
        }
        const step = Math.min(12, spread / 6) * (1 - i / rounds);
        for (const n of nodes) {
            const speed = Math.min(.8, step / (Math.hypot(n.dx, n.dy) || 1));
            n.x += n.dx * speed;
            n.y += n.dy * speed;
        }
        if (performance.now() - start > 10) {
            await new Promise(requestAnimationFrame);
            signal.throwIfAborted();
            start = performance.now();
        }
    }
}

export class SourceNetwork {
    constructor(stage, nodes, select, signal) {
        this.canvas = stage.querySelector('canvas');
        this.ctx = this.canvas.getContext('2d');
        this.tip = stage.querySelector('.sg-tip');
        this.zoomText = stage.querySelector('output');
        this.hover = -1;
        this.selected = -1;
        this.nodes = nodes;
        this.visible = nodes;
        this.pointers = new Map();
        this.observer = new ResizeObserver(() => this.resize());
        this.observer.observe(stage);
        signal.addEventListener('abort', () => {
            cancelAnimationFrame(this.frame);
            this.observer.disconnect();
            this.tip.hidden = true;
        }, { once: true });
        this.bind(stage, select, signal);
        this.resize();
    }

    // Focus spreads only direct neighbors around the file. The original layout and
    // dragged positions remain intact when the user returns to the full graph.
    show(files, selected, focused, refit, matches) {
        this.hover = this.previewId = -1;
        this.connections = matches?.map(n => n.id);
        this.tip.hidden = true;
        this.selected = selected;
        this.focused = focused;
        this.visible = files;
        if (focused) {
            const center = { ...this.nodes[selected], x: 0, y: 0 };
            const ring = files.map((n, i) => {
                const angle = i * Math.PI * (3 - Math.sqrt(5));
                const radius = Math.sqrt(i + 6) * 25;
                return { ...n, x: Math.cos(angle) * radius, y: Math.sin(angle) * radius };
            });
            this.visible = [center, ...ring];
        }
        this.byId = new Map(this.visible.map(n => [n.id, n]));
        if (refit || focused) this.fit();
        else if (selected >= 0) {
            const { x, y } = this.nodes[selected];
            this.tx = this.width / 2 - x * this.scale;
            this.ty = this.height / 2 - y * this.scale;
        }
        this.schedule();
    }

    resize() {
        const { clientWidth: w, clientHeight: h } = this.canvas;
        if (!w || !h) return;
        const ratio = Math.min(window.devicePixelRatio || 1, 2);
        if (this.width === w && this.height === h && this.ratio === ratio) return;
        this.ratio = ratio;
        this.width = w;
        this.height = h;
        this.canvas.width = Math.round(w * ratio);
        this.canvas.height = Math.round(h * ratio);
        this.ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
        this.fit();
    }

    fit() {
        if (!this.width) return;
        const xs = this.visible.map(n => n.x), ys = this.visible.map(n => n.y);
        const left = xs.length ? Math.min(...xs) : 0, right = xs.length ? Math.max(...xs) : 0;
        const top = ys.length ? Math.min(...ys) : 0, bottom = ys.length ? Math.max(...ys) : 0;
        this.base = this.scale = Math.max(.01, Math.min((this.width - 78) / Math.max(60, right - left),
            (this.height - 100) / Math.max(60, bottom - top), 4));
        this.tx = (this.width - (right + left) * this.scale) / 2;
        this.ty = (this.height - (bottom + top) * this.scale) / 2;
        this.schedule();
    }

    // Store the center in graph coordinates so Back also works across fullscreen changes.
    viewport() {
        if (!this.scale) return null;
        return {
            x: (this.width / 2 - this.tx) / this.scale,
            y: (this.height / 2 - this.ty) / this.scale,
            zoom: this.scale / this.base
        };
    }

    restoreViewport(view) {
        if (!view || !this.base) return;
        this.scale = this.base * view.zoom;
        this.tx = this.width / 2 - view.x * this.scale;
        this.ty = this.height / 2 - view.y * this.scale;
        this.schedule();
    }

    zoom(amount, x = this.width / 2, y = this.height / 2) {
        const scale = Math.max(.2 * this.base, Math.min(this.base * 24, this.scale * amount));
        this.tx = x - (x - this.tx) * scale / this.scale;
        this.ty = y - (y - this.ty) * scale / this.scale;
        this.scale = scale;
        this.schedule();
    }

    preview(id) {
        this.previewId = id;
        this.schedule();
    }

    schedule() {
        if (!this.frame && this.width) this.frame = requestAnimationFrame(() => {
            this.frame = 0;
            this.draw();
        });
    }

    draw() {
        const c = this.ctx, zoom = this.scale / this.base;
        const preview = this.hover >= 0 ? this.hover : this.previewId;
        const active = this.selected >= 0 ? this.selected : preview;
        const highlight = this.byId.get(active);
        const neighbors = new Set(this.connections ?? highlight?.links);
        this.zoomText.textContent = Math.round(zoom * 100) + '%';
        c.clearRect(0, 0, this.width, this.height);
        for (const n of this.visible) {
            n.sx = n.x * this.scale + this.tx;
            n.sy = n.y * this.scale + this.ty;
            n.r = Math.min(12, (1.3 + Math.min(5, Math.sqrt(n.links.length) * .30)) *
                Math.max(.6, Math.sqrt(zoom)) * (this.visible.length < 120 ? 1.65 : 1));
        }

        // Draw background links in one batch, then emphasize all links to the active file.
        if (!this.focused) {
            c.strokeStyle = highlight ? '#9bb9ed0d' : this.visible.length > 500 ? '#91baf50e' : '#accfff40';
            c.lineWidth = .7;
            c.beginPath();
            for (const n of this.visible) {
                for (const id of n.links) {
                    if (id >= n.id) break; // Adjacencies are sorted, and symmetric.
                    const other = this.byId.get(id);
                    if (!other) continue;
                    c.moveTo(n.sx, n.sy);
                    c.lineTo(other.sx, other.sy);
                }
            }
            c.stroke();
        }
        if (highlight) {
            c.strokeStyle = neighbors.size > 70 ? '#9abdfc66' : '#9abdfcbd';
            c.lineWidth = 1.25;
            c.beginPath();
            for (const id of neighbors) {
                const other = this.byId.get(id);
                if (!other) continue;
                c.moveTo(highlight.sx, highlight.sy);
                c.lineTo(other.sx, other.sy);
            }
            c.stroke();
        }
        for (const n of this.visible) {
            if (n.sx < -18 || n.sy < -18 || n.sx > this.width + 18 || n.sy > this.height + 18) continue;
            const main = n.id === active || n.id === preview;
            c.globalAlpha = main || neighbors.has(n.id) ? 1 : highlight ? .19 : n.links.length > 8 ? .97 : .75;
            c.fillStyle = n.color;
            c.beginPath();
            c.arc(n.sx, n.sy, n.r, 0, Math.PI * 2);
            c.fill();
            if (main) {
                c.strokeStyle = '#fff';
                c.lineWidth = 1.7;
                c.beginPath();
                c.arc(n.sx, n.sy, n.r + 3, 0, Math.PI * 2);
                c.stroke();
            }
        }
        c.globalAlpha = 1;
        const boxes = [];
        c.font = 'bold 11px system-ui, sans-serif';
        const label = n => {
            const text = n.label.length > 32 ? n.label.slice(0, 19) + '…' + n.label.slice(-10) : n.label;
            const w = c.measureText(text).width + 14, x = n.sx - w / 2, y = n.sy + n.r + 7;
            if (x < 4 || x + w > this.width - 4 || y < 44 || y > this.height - 64) return;
            if (boxes.some(b => x < b.x + b.w + 6 && x + w + 6 > b.x && Math.abs(b.y - y) < 32)) return;
            boxes.push({ x, y, w });
            c.fillStyle = '#0d172be8';
            c.beginPath();
            c.roundRect(x, y, w, 20, 5);
            c.fill();
            c.fillStyle = '#f0f5ff';
            c.fillText(text, x + 7, y + 14);
        };
        if (highlight) label(highlight);
        if (preview !== active && this.byId.has(preview)) label(this.byId.get(preview));
        for (const n of this.visible) {
            if (boxes.length >= Math.min(40, 6 * zoom + (this.focused ? 8 : 0))) break;
            if (n !== highlight && n.id !== preview && (!highlight || neighbors.has(n.id))) label(n);
        }
    }

    hit(x, y) {
        let best = null, distance = Infinity;
        for (const n of this.visible) {
            const d = (n.sx - x) ** 2 + (n.sy - y) ** 2;
            if (d < distance && d <= Math.max(9, n.r + 4) ** 2) {
                distance = d;
                best = n;
            }
        }
        return best;
    }

    bind(stage, select, signal) {
        const canvas = this.canvas, pointers = this.pointers;
        const on = (event, handler) => canvas.addEventListener(event, handler, { signal });
        const point = e => ({ x: e.offsetX, y: e.offsetY });
        const distance = () => {
            const [a, b] = pointers.values();
            return Math.hypot(a.x - b.x, a.y - b.y) || 1;
        };
        let drag;
        const hover = n => {
            const id = n?.id ?? -1;
            if (id === this.hover) return;
            this.hover = id;
            this.tip.hidden = !n;
            canvas.style.cursor = n ? 'pointer' : 'grab';
            if (n) {
                this.tip.textContent = n.path + ' · ' + n.links.length.toLocaleString() + ' links';
                this.tip.style.left = Math.max(5, Math.min(n.sx + 12, this.width - this.tip.offsetWidth - 5)) + 'px';
                this.tip.style.top = Math.max(5, n.sy - this.tip.offsetHeight - 10) + 'px';
            }
            this.schedule();
        };
        on('pointerdown', e => {
            if (e.button !== 0) return;
            canvas.setPointerCapture(e.pointerId);
            const p = point(e);
            pointers.set(e.pointerId, p);
            drag = { ...p, node: this.hit(p.x, p.y), moved: pointers.size > 1 };
            hover(null);
            canvas.style.cursor = 'grabbing';
        });
        on('pointermove', e => {
            const p = point(e), prev = pointers.get(e.pointerId);
            if (!prev) return hover(this.hit(p.x, p.y));
            if (!drag.moved && Math.hypot(p.x - drag.x, p.y - drag.y) < 4) return;
            drag.moved = true;
            if (pointers.size === 2) {
                const before = distance();
                pointers.set(e.pointerId, p);
                const [a, b] = pointers.values();
                this.zoom(distance() / before, (a.x + b.x) / 2, (a.y + b.y) / 2);
                drag.node = null;
            } else {
                pointers.set(e.pointerId, p);
                if (drag.node) {
                    drag.node.x += (p.x - prev.x) / this.scale;
                    drag.node.y += (p.y - prev.y) / this.scale;
                } else {
                    this.tx += p.x - prev.x;
                    this.ty += p.y - prev.y;
                }
                this.schedule();
            }
        });
        on('pointerleave', () => hover(null));
        on('lostpointercapture', e => pointers.delete(e.pointerId));
        on('pointerup', e => {
            if (!pointers.delete(e.pointerId)) return;
            if (!drag.moved) select(drag.node?.id ?? -1);
            canvas.style.cursor = 'grab';
        });
        on('wheel', e => {
            e.preventDefault();
            hover(null);
            this.zoom(Math.exp(-Math.max(-.45, Math.min(.45, e.deltaY * .002))), e.offsetX, e.offsetY);
        });
        on('keydown', e => {
            switch (e.key) {
                case 'ArrowLeft': this.tx += 40; break;
                case 'ArrowRight': this.tx -= 40; break;
                case 'ArrowUp': this.ty += 40; break;
                case 'ArrowDown': this.ty -= 40; break;
                case '+': case '=': this.zoom(1.3); break;
                case '-': this.zoom(1 / 1.3); break;
                case '0': this.fit(); break;
                default: return;
            }
            e.preventDefault();
            this.schedule();
        });
        stage.querySelector('[data-view="fit"]').addEventListener('click', () => this.fit(), { signal });
        stage.querySelector('[data-view="in"]').addEventListener('click', () => this.zoom(1.3), { signal });
        stage.querySelector('[data-view="out"]').addEventListener('click', () => this.zoom(1 / 1.3), { signal });
    }
}
