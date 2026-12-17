/**
 * Live agent-run graph — conversation-flow skeleton from GET /api/agent-runs/{id}/graph.
 * Coding also supplies the registered team, independently of the observed routes.
 */
(function (global) {
    'use strict';

    var LABELS = {
        'Scene Memory agent': 'Memory agent',
        'Render agent': 'Render',
        'Project agent': 'Project',
        'Editor agent': 'Editor',
        'Continuity critic': 'Visual critic',
        'Visual critic': 'Visual critic',
        Human: 'You'
    };
    var COLORS = {
        llm: '#B6A3FF',
        model: '#B6A3FF',
        memory: '#FFBE79',
        tool: '#9CB7D3',
        output: '#9CB7D3',
        human: '#64E7D2',
        agent: '#64E7D2'
    };
    var NODE_W = 170;
    var NODE_H = 100;
    var LAYOUT_PAD = 40;
    var MIN_GAP_X = 36;
    var MIN_GAP_Y = 20;

    function label(id) {
        if (LABELS[id]) return LABELS[id];
        if (String(id).indexOf('Ollama · ') === 0) return 'Ollama';
        return id;
    }

    function color(kind) {
        return COLORS[kind] || COLORS.agent;
    }

    function kindLabel(kind) {
        if (kind === 'llm') return 'LLM';
        if (kind === 'model') return 'MODEL EVIDENCE';
        if (kind === 'human') return 'INPUT';
        if (kind === 'output') return 'OUTPUT';
        if (kind === 'tool') return 'TOOL';
        return String(kind || 'agent').toUpperCase();
    }

    /** Prefer flow-editor label in detail; fall back to short kind hints. */
    function titleText(id, node) {
        if (node && node.detail) return node.detail;
        return label(id);
    }

    function detailText(id, node) {
        var kind = (node && node.kind) || 'agent';
        if (kind === 'llm') return (node && node.detail) || String(id).replace(/^Ollama · /, '');
        if (kind === 'model') return 'Reported by Cynelo';
        if (kind === 'human') return 'Start of the flow';
        if (kind === 'output') return 'End of the flow';
        if (kind === 'tool') return id === 'Sandbox' ? 'Isolated checks' : 'Cynelo API';
        if (kind === 'memory') return 'Recorded facts';
        if (kind === 'agent') return 'Actor mailbox';
        return (node && node.detail) || kind;
    }

    function edgeKey(from, to) {
        return [from, to].sort().join('\n');
    }

    function flowLocked(snapshot, nodes) {
        if (!snapshot || !nodes || !Object.keys(nodes).length) return false;
        if (snapshot.flow) return true;
        if (snapshot.layouts && Object.keys(snapshot.layouts).length) return true;
        return false;
    }

    /** Collapse observed specialists/tools onto the conversation-flow mailboxes. */
    function mapOntoFlow(endpoint, flowIds) {
        if (!endpoint) return endpoint;
        if (flowIds[endpoint]) return endpoint;
        if (endpoint.startsWith('Ollama · ')) return flowIds.Ollama ? 'Ollama' : null;
        if (flowIds.Output && (/Finished/i.test(endpoint) || endpoint === 'Output')) return 'Output';
        if (flowIds.Human && (endpoint === 'Human' || endpoint === 'You')) return 'Human';
        if (flowIds['Audio Engineer'] && /Audio|Speech|Narrat|Mix|RoFormer/i.test(endpoint)) return 'Audio Engineer';
        if (flowIds.Director) return 'Director';
        var keys = Object.keys(flowIds);
        for (var i = 0; i < keys.length; i++) {
            if (keys[i] !== 'Human' && keys[i] !== 'Output') return keys[i];
        }
        return keys[0] || endpoint;
    }

    function buildTopology(snapshot, events) {
        var nodes = {};
        var edges = {};
        (snapshot && snapshot.nodes || []).forEach(function (n) {
            if (n && n.id) nodes[n.id] = { id: n.id, kind: n.kind || 'agent', detail: n.detail };
        });
        (snapshot && snapshot.edges || []).forEach(function (e) {
            if (!e || !e.from || !e.to) return;
            edges[edgeKey(e.from, e.to)] = e;
        });
        // When Agctor sent the conversation flow, never grow a second observed topology.
        if (flowLocked(snapshot, nodes)) return { nodes: nodes, edges: edges, locked: true };

        (events || []).forEach(function (ev) {
            var route = ev && ev.route;
            if (!route || !route.from || !route.to || route.from === route.to) return;
            ['from', 'to'].forEach(function (side) {
                var id = route[side];
                var kindKey = side + 'Kind';
                var detailKey = side + 'Detail';
                nodes[id] = {
                    id: id,
                    kind: id === 'Human' ? 'human' : (route[kindKey] || (nodes[id] && nodes[id].kind) || 'agent'),
                    detail: route[detailKey] || (nodes[id] && nodes[id].detail)
                };
            });
            edges[edgeKey(route.from, route.to)] = route;
        });
        return { nodes: nodes, edges: edges, locked: false };
    }

    function columnIndex(id, kind) {
        if (id === 'Director' || id === 'Tech Lead' || kind === 'human') return 0;
        if (kind === 'agent') return 1;
        if (kind === 'model') return 3;
        return 2;
    }

    // The roster describes available agents. Only real handoffs light up a route or animate it.
    function teamTopology(team, observed) {
        var nodes = { Human: { kind: 'human' }, 'Tech Lead': { kind: 'agent', purpose: 'Coordinates the team' } };
        var points = { Human: { x: 0, y: 0 }, 'Tech Lead': { x: 0, y: 136 } };
        var edges = {};
        function connect(from, to) {
            var key = edgeKey(from, to);
            edges[key] = { from: from, to: to, idle: !observed.edges[key] };
        }
        connect('Human', 'Tech Lead');
        team.forEach(function (member, i) {
            nodes[member.name] = { kind: 'agent', purpose: member.purpose, idle: !observed.nodes[member.name] };
            points[member.name] = { x: (i - (team.length - 1) / 2) * (NODE_W + 22), y: 324 };
            connect('Tech Lead', member.name);
        });
        // Keep real model and tool endpoints even in the roster view.
        var services = Object.keys(observed.nodes).filter(id => !nodes[id]);
        services.forEach(function (id, i) {
            nodes[id] = observed.nodes[id];
            points[id] = { x: (i - (services.length - 1) / 2) * 212, y: 536 };
        });
        Object.assign(edges, observed.edges);
        return { nodes: nodes, edges: edges, points: points };
    }

    function layoutColumns(topology, width, height) {
        var columns = [[], [], [], []];
        Object.keys(topology.nodes).forEach(function (id) {
            columns[columnIndex(id, topology.nodes[id].kind)].push(id);
        });
        columns.forEach(function (c) { c.sort(); });
        var used = columns.filter(function (c) { return c.length; });
        var positions = {};
        var contentW = Math.max(width, used.length * 205);
        var contentH = Math.max(height, columns.reduce(function (m, c) { return Math.max(m, c.length); }, 1) * 124 + 36);
        used.forEach(function (col, i) {
            col.forEach(function (id, j) {
                positions[id] = {
                    x: ((i + 0.5) * contentW) / used.length,
                    y: ((j + 0.5) * contentH) / col.length
                };
            });
        });
        return { positions: positions, width: contentW, height: contentH };
    }

    /** LTR columns: Human/Director | agents | tools/LLM/memory | output. */
    function flowLayoutColumn(id, kind) {
        if (kind === 'human' || id === 'Human' || id === 'Director' || id === 'Tech Lead') return 0;
        if (kind === 'output' || id === 'Output') return 3;
        if (kind === 'agent') return 1;
        return 2;
    }

    /** Place cards at saved centers (Edit-flow / drag-save). Same picture as Cynelo. */
    function layoutAbsolute(points, width, height) {
        var minL = Infinity, minT = Infinity, maxR = -Infinity, maxB = -Infinity;
        points.forEach(function (p) {
            minL = Math.min(minL, p.x - NODE_W / 2);
            minT = Math.min(minT, p.y - NODE_H / 2);
            maxR = Math.max(maxR, p.x + NODE_W / 2);
            maxB = Math.max(maxB, p.y + NODE_H / 2);
        });
        var ox = minL < LAYOUT_PAD ? LAYOUT_PAD - minL : 0;
        var oy = minT < LAYOUT_PAD ? LAYOUT_PAD - minT : 0;
        var positions = {};
        points.forEach(function (p) {
            positions[p.id] = { x: p.x + ox, y: p.y + oy };
        });
        return {
            positions: positions,
            width: Math.max(NODE_W + LAYOUT_PAD * 2, maxR + ox + LAYOUT_PAD),
            height: Math.max(NODE_H + LAYOUT_PAD * 2, maxB + oy + LAYOUT_PAD)
        };
    }

    /**
     * Prefer saved Edit-flow positions (absolute). Without layouts, pack LTR columns.
     */
    function layoutFlowColumns(topology, width, height, savedLayouts) {
        var ids = Object.keys(topology.nodes);
        var maxX = -Infinity;
        var minY = Infinity;
        var points = [];
        if (savedLayouts) {
            ids.forEach(function (id) {
                var p = savedLayouts[id];
                if (!p || !isFinite(Number(p.x)) || !isFinite(Number(p.y))) return;
                maxX = Math.max(maxX, Number(p.x));
                minY = Math.min(minY, Number(p.y));
                points.push({ id: id, x: Number(p.x), y: Number(p.y) });
            });
        }
        if (points.length) {
            var placed = {};
            points.forEach(function (p) { placed[p.id] = true; });
            var missingI = 0;
            ids.forEach(function (id) {
                if (placed[id]) return;
                points.push({
                    id: id,
                    x: (isFinite(maxX) ? maxX : 0) + 220,
                    y: (isFinite(minY) ? minY : 0) + missingI * 140
                });
                missingI += 1;
            });
            return layoutAbsolute(points, width, height);
        }

        var byCol = { 0: [], 1: [], 2: [], 3: [] };
        ids.forEach(function (id) {
            var kind = topology.nodes[id] && topology.nodes[id].kind;
            byCol[flowLayoutColumn(id, kind)].push({ id: id, y: 0 });
        });
        Object.keys(byCol).forEach(function (c) {
            byCol[c].sort(function (a, b) {
                return String(a.id).localeCompare(String(b.id));
            });
        });
        var usedCols = [0, 1, 2, 3].filter(function (c) { return byCol[c].length; });
        if (!usedCols.length) return layoutColumns(topology, width, height);
        var cols = usedCols.length;
        var rows = usedCols.reduce(function (m, c) { return Math.max(m, byCol[c].length); }, 1);
        var minStepX = NODE_W + (topology.locked ? MIN_GAP_X : 124);
        var minStepY = NODE_H + MIN_GAP_Y;
        var usedW = (cols - 1) * minStepX + NODE_W;
        var usedH = (rows - 1) * minStepY + NODE_H;
        var compactW = usedW + LAYOUT_PAD * 2;
        var compactH = usedH + LAYOUT_PAD * 2;
        var contentW = Math.max(compactW, Math.min(width, compactW * 1.08));
        var contentH = Math.max(compactH, Math.min(height, compactH * 1.08));
        var originX = (contentW - usedW) / 2;
        var originY = (contentH - usedH) / 2;
        var positions = {};
        usedCols.forEach(function (colKey, c) {
            var list = byCol[colKey];
            var top = (rows - list.length) / 2;
            list.forEach(function (item, r) {
                positions[item.id] = {
                    x: originX + NODE_W / 2 + c * minStepX,
                    y: originY + NODE_H / 2 + (top + r) * minStepY
                };
            });
        });
        return { positions: positions, width: contentW, height: contentH };
    }

    /** Prefer Edit-flow layouts; fall back to kind columns. */
    function layout(topology, width, height, savedLayouts) {
        return layoutFlowColumns(topology, width, height, savedLayouts);
    }

    function create(host, options) {
        options = options || {};
        var root = document.createElement('div');
        root.className = 'arg-root';
        root.innerHTML =
            '<div class="arg-toolbar">' +
            '  <label class="arg-focus-wrap"><span class="arg-sr">Focus</span>' +
            '    <select class="arg-focus" aria-label="Focus agent connections">' +
            '      <option value="">Conversation flow</option>' +
            '    </select>' +
            '  </label>' +
            '  <div class="arg-zoom-controls">' +
            '    <button type="button" class="arg-reset" disabled>Reset layout</button>' +
            '    <button type="button" class="arg-fit" title="Fit graph">Fit graph</button>' +
            '    <button type="button" class="arg-zoom-out" aria-label="Zoom out">−</button>' +
            '    <span class="arg-zoom-label">100%</span>' +
            '    <button type="button" class="arg-zoom-in" aria-label="Zoom in">+</button>' +
            '    <button type="button" class="arg-fullscreen" aria-pressed="false">Full screen</button>' +
            '  </div>' +
            '</div>' +
            '<div class="arg-viewport" role="group" aria-label="Agent run graph">' +
            '  <canvas class="arg-canvas" aria-hidden="true"></canvas>' +
            '  <div class="arg-world">' +
            '    <div class="arg-nodes"></div>' +
            '    <p class="arg-empty">Loading agent topology…</p>' +
            '  </div>' +
            '</div>' +
            '<div class="arg-legend"><span>Drag nodes to arrange · Drag background to pan · Scroll to zoom</span>' +
            '<span class="arg-save" role="status"></span></div>';
        host.replaceChildren(root);

        var viewport = root.querySelector('.arg-viewport');
        var world = root.querySelector('.arg-world');
        var canvas = root.querySelector('.arg-canvas');
        var nodesEl = root.querySelector('.arg-nodes');
        var emptyEl = root.querySelector('.arg-empty');
        var focusEl = root.querySelector('.arg-focus');
        var zoomLabel = root.querySelector('.arg-zoom-label');
        var ctx = canvas.getContext('2d');
        var reset = root.querySelector('.arg-reset');
        var full = root.querySelector('.arg-fullscreen');
        var status = root.querySelector('.arg-save');
        var scope = options.layoutKey || options.scenarioUrl || options.topologyUrl;
        var teamView = !!options.team?.length && !options.followRun;
        var storageKey;
        var aliases = { Director: 'Tech Lead', 'File Editor': 'Coder' };
        options.team?.forEach(function (member) {
            member.phases.forEach(function (phase) { aliases[phase] = member.name; });
        });
        var positions = new Map();
        var scene, drag, expanded;

        // Persist only overrides. The scenario's editable flow and other runs stay untouched.
        function loadLayout() {
            positions.clear();
            status.textContent = '';
            storageKey = scope && 'agctor.graph.layout.v1:' + scope + (teamView ? '/team' : '');
            if (storageKey) {
                try {
                    var stored = JSON.parse(localStorage.getItem(storageKey) || '[]');
                    if (Array.isArray(stored)) stored.forEach(function (point) {
                        if (!point || typeof point.id !== 'string' || !Number.isFinite(point.x) || !Number.isFinite(point.y)) return;
                        var id = scope.startsWith('coding/') && aliases[point.id] || point.id;
                        positions.set(id, { x: point.x, y: point.y });
                    });
                } catch (_) { status.textContent = 'Saved layout unavailable'; }
            }
            reset.disabled = !positions.size;
        }
        loadLayout();
        function saveLayout() {
            reset.disabled = !positions.size;
            try {
                if (!storageKey) throw new Error('No layout key');
                if (positions.size) {
                    var points = Array.from(positions, function (entry) {
                        return { id: entry[0], x: entry[1].x, y: entry[1].y };
                    });
                    localStorage.setItem(storageKey, JSON.stringify(points));
                } else localStorage.removeItem(storageKey);
                status.textContent = positions.size ? 'Layout saved in this browser' : 'Layout reset';
            } catch (_) { status.textContent = 'Layout could not be saved'; }
        }

        var state = {
            snapshot: { nodes: [], edges: [], activeCalls: [] },
            events: [],
            flights: [],
            focus: '',
            scale: 1,
            panX: 0,
            panY: 0,
            fitted: false,
            clock: 0,
            raf: 0,
            destroyed: false
        };

        var expiryTimer;
        var trace = global.AgctorRunTrace.create(root, function (rows) {
            pushFlights(rows, true);
        }, function () {
            state.flights = [];
            if (scene) paint();
        });
        var transit = root.querySelector('.arg-transit');

        function visibleIds(topology) {
            var ids = Object.keys(topology.nodes);
            if (!state.focus) return ids;
            var set = {};
            set[state.focus] = true;
            Object.keys(topology.edges).forEach(function (key) {
                var e = topology.edges[key];
                if (e.from === state.focus) set[e.to] = true;
                if (e.to === state.focus) set[e.from] = true;
            });
            Object.keys(topology.edges).forEach(function (key) {
                var e = topology.edges[key];
                var toKind = topology.nodes[e.to] && topology.nodes[e.to].kind;
                if (set[e.from] && (toKind === 'model' || toKind === 'llm' || e.operation === 'Rendering dependency')) set[e.to] = true;
                if (set[e.to] && topology.nodes[e.from]?.kind === 'llm') set[e.from] = true;
            });
            return Object.keys(set);
        }

        function applyTransform() {
            world.style.transform = 'translate(' + state.panX + 'px,' + state.panY + 'px) scale(' + state.scale + ')';
            zoomLabel.textContent = Math.round(state.scale * 100) + '%';
            paint();
        }

        function fit() {
            state.manualView = false;
            var vw = viewport.clientWidth || 640;
            var vh = viewport.clientHeight || 420;
            var points = Object.values(scene.positions);
            if (!points.length) {
                state.fitted = false;
                state.scale = 1;
                state.panX = state.panY = 0;
                applyTransform();
                return;
            }
            var xs = points.map(function (p) { return p.x; });
            var ys = points.map(function (p) { return p.y; });
            var left = Math.min(...xs), right = Math.max(...xs);
            var top = Math.min(...ys), bottom = Math.max(...ys);
            state.scale = Math.max(0.01, Math.min(1.75, (vw - 56) / (right - left + NODE_W),
                (vh - 56) / (bottom - top + NODE_H)));
            state.panX = (vw - (left + right) * state.scale) / 2;
            state.panY = (vh - (top + bottom) * state.scale) / 2;
            state.fitted = !!viewport.clientWidth && !!viewport.clientHeight;
            applyTransform();
        }

        function zoom(factor, x, y) {
            state.manualView = true;
            var next = Math.max(0.01, Math.min(2.2, state.scale * factor));
            state.panX = x - (x - state.panX) * next / state.scale;
            state.panY = y - (y - state.panY) * next / state.scale;
            state.scale = next;
            applyTransform();
        }

        function pendingSet(now, remap) {
            var set = {};
            (state.snapshot.activeCalls || []).forEach(function (c) {
                if (!c) return;
                var until = c.confirmedUntil ? Date.parse(c.confirmedUntil) : 0;
                if (until && until <= now) return;
                var from = remap ? remap(c.from) : c.from;
                var to = remap ? remap(c.to) : c.to;
                if (from) set[from] = true;
                if (to) set[to] = true;
            });
            return set;
        }

        function draw() {
            if (state.destroyed) return;
            var topology = buildTopology(state.snapshot, state.events);
            var focusAgents = Object.keys(topology.nodes).filter(function (id) {
                return topology.nodes[id].kind === 'agent';
            }).sort();
            root.classList.toggle('arg-team', teamView);
            var selected = focusEl.value;
            focusEl.replaceChildren();
            if (options.team?.length) focusEl.appendChild(new Option('Coding team', '@team'));
            var allOpt = document.createElement('option');
            allOpt.value = '';
            allOpt.textContent = 'Conversation flow';
            focusEl.appendChild(allOpt);
            focusAgents.forEach(function (id) {
                var opt = document.createElement('option');
                opt.value = id;
                opt.textContent = titleText(id, topology.nodes[id]);
                focusEl.appendChild(opt);
            });
            allOpt.disabled = !!options.team?.length && !focusAgents.length;
            if (teamView) {
                focusEl.value = '@team';
                topology = teamTopology(options.team, topology);
            } else if (selected && focusAgents.indexOf(selected) >= 0) focusEl.value = selected;
            else { focusEl.value = ''; state.focus = ''; }

            var keep = {};
            visibleIds(topology).forEach(function (id) { keep[id] = topology.nodes[id]; });
            var filtered = { nodes: keep, edges: {} };
            Object.keys(topology.edges).forEach(function (key) {
                var e = topology.edges[key];
                if (keep[e.from] && keep[e.to]) filtered.edges[key] = e;
            });

            // Prefer canonical layouts from the graph API (projected from flow.ui.nodeLayouts).
            var savedLayouts = (state.snapshot && state.snapshot.layouts)
                || (state.snapshot && state.snapshot.flow && state.snapshot.flow.ui && state.snapshot.flow.ui.nodeLayouts)
                || null;
            // Use the full topology for stable coordinates across focus filters and viewport sizes.
            var automatic = topology.points || layout(topology, 0, 0, savedLayouts).positions;
            var visible = Object.create(null);
            Object.keys(keep).forEach(function (id) {
                visible[id] = positions.get(id) || automatic[id];
            });
            var width = viewport.clientWidth || 640, height = viewport.clientHeight || 420;
            world.style.width = width + 'px';
            world.style.height = height + 'px';
            if (canvas.width !== width) canvas.width = width;
            if (canvas.height !== height) canvas.height = height;

            var flowIds = {};
            Object.keys(filtered.nodes).forEach(function (id) { flowIds[id] = true; });
            var remap = function (id) {
                return topology.locked ? mapOntoFlow(id, topology.nodes) : id;
            };
            // A locked flow can use one provider card for several models.
            // Keep the editor layout and project the actual model names onto it.
            var models = new Map();
            var callers = new Map();
            function noteModel(id, detail) {
                var nodeId = remap(id);
                if (!detail || !nodeId || !flowIds[nodeId] || filtered.nodes[nodeId].kind !== 'llm') return;
                if (!models.has(nodeId)) models.set(nodeId, new Set());
                models.get(nodeId).add(detail);
            }
            state.events.forEach(function (event) {
                var route = event.route;
                if (route?.toKind === 'llm') {
                    noteModel(route.to, route.toDetail);
                    var caller = remap(route.from);
                    if (caller && filtered.nodes[caller]?.kind === 'agent' && route.toDetail) {
                        if (!callers.has(caller)) callers.set(caller, new Set());
                        callers.get(caller).add(route.toDetail);
                    }
                }
                if (route?.fromKind === 'llm') noteModel(route.from, route.fromDetail);
            });
            var keys = JSON.stringify(Object.keys(visible));
            if (scene?.keys !== keys && !state.manualView) state.fitted = false;

            var cards = new Map();
            scene = { positions: visible, cards: cards, filtered: filtered, remap: remap, keys: keys };
            var focused = document.activeElement;
            var focusedId = nodesEl.contains(focused) && focused.dataset.id;
            var nodeCount = Object.keys(visible).length;
            emptyEl.hidden = nodeCount > 0;
            if (!nodeCount) {
                emptyEl.textContent = 'No flow graph yet. Edit the conversation flow, then start a sequence to watch live activity.';
            }
            nodesEl.replaceChildren();
            Object.keys(visible).forEach(function (id) {
                var node = filtered.nodes[id];
                var kind = node.kind || 'agent';
                var el = document.createElement('div');
                el.className = node.idle ? 'arg-node arg-idle' : 'arg-node';
                el.tabIndex = 0;
                el.dataset.id = id;
                el.title = 'Drag or use arrow keys to move. Hold Shift for larger steps.';
                cards.set(id, el);
                place(el, visible[id]);
                el.style.borderColor = node.idle ? '#485769' : color(kind);
                el.dataset.kind = kind;
                var title = kind === 'llm' ? String(id).split(' · ')[0] : titleText(id, node);
                var description = models.has(id) ? Array.from(models.get(id)).join(' · ') :
                    callers.has(id) ? Array.from(callers.get(id)).join(' · ') :
                    node.purpose || detailText(id, node);
                el.title = title + ' · ' + description + '\n' + el.title;
                function textNode(tag, cls, value) {
                    var part = document.createElement(tag);
                    part.className = cls;
                    part.textContent = value;
                    return part;
                }
                el.append(textNode('span', 'arg-kind', node.idle ? 'IDLE' : id === 'Tech Lead' ? 'DIRECTOR' : kindLabel(kind)),
                    textNode('strong', 'arg-title', title),
                    textNode('span', 'arg-detail', description));
                nodesEl.appendChild(el);
            });
            if (focusedId && cards.has(focusedId)) cards.get(focusedId).focus({ preventScroll: true });
            if (!state.fitted) fit();
            else applyTransform();
        }

        function place(card, point) {
            card.style.left = (point.x - NODE_W / 2) + 'px';
            card.style.top = (point.y - NODE_H / 2) + 'px';
        }

        function flightPoint(a, b, t) {
            if (teamView) {
                var ease = t * t * (3 - 2 * t);
                return { x: a.x + (b.x - a.x) * ease, y: a.y + (b.y - a.y) * (1.5 * t - 0.5 * ease) };
            }
            return { x: a.x + (b.x - a.x) * t, y: a.y + (b.y - a.y) * t - 56 * (1 - t) * t };
        }

        // Only paint the visible canvas. Large or negative node positions never grow the bitmap.
        function paint() {
            var filtered = scene.filtered, remap = scene.remap;
            var now = Date.now();
            var pending = pendingSet(now, remap);
            var active = {};
            Object.keys(pending).forEach(function (id) { active[id] = true; });
            var hadFlights = state.flights.length > 0;
            while (state.flights.length && state.flights[0].end <= now) state.flights.shift();
            var current = state.flights[0];
            if (current) {
                trace.show(current.row, current.replay ? 'Replay' : 'Live');
                active[remap(current.from)] = active[remap(current.to)] = true;
            } else if (hadFlights) trace.latest();

            scene.cards.forEach(function (card, id) {
                card.classList.toggle('arg-node-hot', !!active[id]);
                card.classList.toggle('arg-pending', !!pending[id]);
            });
            ctx.setTransform(1, 0, 0, 1, 0, 0);
            ctx.clearRect(0, 0, canvas.width, canvas.height);
            ctx.setTransform(state.scale, 0, 0, state.scale, state.panX, state.panY);
            ctx.lineWidth = 1.4;
            ctx.setLineDash([5, 6]);
            Object.keys(filtered.edges).forEach(function (key) {
                var e = filtered.edges[key];
                var a = scene.positions[e.from];
                var b = scene.positions[e.to];
                if (!a || !b) return;
                var midX = (a.x + b.x) / 2;
                var midY = (a.y + b.y) / 2 - 28;
                var stroke = color((filtered.nodes[e.to] && filtered.nodes[e.to].kind) || 'agent');
                ctx.strokeStyle = e.idle ? '#71869c88' : stroke + '99';
                ctx.beginPath();
                ctx.moveTo(a.x, a.y);
                if (teamView) {
                    var middle = (a.y + b.y) / 2;
                    ctx.bezierCurveTo(a.x, middle, b.x, middle, b.x, b.y);
                } else ctx.quadraticCurveTo(midX, midY, b.x, b.y);
                ctx.stroke();
            });
            ctx.setLineDash([]);

            // Each packet travels once, in the recorded direction. A waiting call
            // keeps the node illuminated without inventing return traffic.
            if (current) {
                var a = scene.positions[remap(current.from)];
                var b = scene.positions[remap(current.to)];
                var t = (now - current.started) / current.duration;
                transit.style.setProperty('--flight', (t * 100) + '%');
                if (a && b && a !== b) {
                    var stroke = { model: '#c0a6ff', reply: '#89bcff', send: '#62e3ce', error: '#ff9e9e' }[current.row.tone];
                    ctx.save();
                    ctx.strokeStyle = stroke;
                    ctx.shadowColor = stroke;
                    ctx.shadowBlur = 10;
                    ctx.lineCap = 'round';
                    ctx.lineWidth = 3.5 / state.scale;
                    ctx.beginPath();
                    // Keep the packet visible for the whole trip between card edges.
                    var inset = Math.min(.46, NODE_W / (2 * Math.abs(a.x - b.x)),
                        NODE_H / (2 * Math.abs(a.y - b.y)));
                    for (var i = 0; i <= 12; i++) {
                        var point = flightPoint(a, b, inset + (1 - 2 * inset) * Math.max(0, t - (12 - i) * .016));
                        if (i) ctx.lineTo(point.x, point.y);
                        else ctx.moveTo(point.x, point.y);
                    }
                    ctx.stroke();
                    ctx.fillStyle = '#fff';
                    ctx.beginPath();
                    ctx.arc(point.x, point.y, 4.5 / state.scale, 0, Math.PI * 2);
                    ctx.fill();
                    ctx.restore();
                }
            }
        }

        function tick(time) {
            state.raf = 0;
            if (state.destroyed) return;
            if (time - state.clock >= 28) {
                state.clock = time;
                paint();
            }
            if (state.flights.length) wake();
        }

        function wake() {
            if (!state.raf && !state.destroyed) state.raf = requestAnimationFrame(tick);
        }

        function pushFlights(rows, replay) {
            if (trace.paused) return;
            var batch = rows.filter(row => row.routed);
            if (!batch.length) return;
            if (replay || state.flights[0]?.replay) state.flights = [];
            // Bound visual lag on bursts. The full trace remains selectable.
            var now = Date.now();
            var duration = replay ? 900 : Math.min(850, Math.max(240, 1850 / batch.length));
            var start = Math.max(now, state.flights.at(-1)?.end || 0);
            batch.forEach(function (row) {
                var route = row.event.route;
                state.flights.push({ row, from: route.from, to: route.to, started: start,
                    end: start + duration, duration, replay });
                start += duration;
            });
            if (state.flights.length > 12) {
                state.flights = state.flights.slice(-12);
                state.flights.forEach(function (entry, i) {
                    entry.started = now + i * 240;
                    entry.duration = 240;
                    entry.end = entry.started + 240;
                });
            }
            wake();
        }

        function setData(snapshot, events, opts) {
            if (state.destroyed) return;
            opts = opts || {};
            state.snapshot = snapshot || { nodes: [], edges: [], activeCalls: [] };
            var restart = (events || []).findLastIndex(event => event.kind === 'restarted');
            if (restart >= 0) {
                events = events.slice(restart);
                opts = { ...opts, replaceEvents: true };
            }
            var fresh = trace.add(events || [], opts.replaceEvents);
            if (opts.replaceEvents) {
                state.events = [];
                state.flights = [];
            }
            for (var entry of fresh) state.events.push(entry.event);
            if (opts.history && !opts.replaceEvents) trace.latest();
            if (!opts.replaceEvents && !opts.history) pushFlights(fresh, false);
            clearTimeout(expiryTimer);
            function scheduleExpiry() {
                var now = Date.now();
                var next = (state.snapshot.activeCalls || []).map(call => Date.parse(call.confirmedUntil))
                    .filter(until => until > now).sort((a,b) => a - b)[0];
                if (next) expiryTimer = setTimeout(function () {
                    paint();
                    scheduleExpiry();
                }, next - now + 1);
            }
            scheduleExpiry();
            draw();
            if (state.flights.length) wake();
        }

        focusEl.addEventListener('change', function () {
            var nextTeam = !!options.team?.length && focusEl.value === '@team';
            if (nextTeam !== teamView) {
                teamView = nextTeam;
                loadLayout();
            }
            state.focus = teamView ? '' : focusEl.value;
            state.fitted = false;
            draw();
        });
        root.querySelector('.arg-fit').addEventListener('click', function () { fit(); });
        reset.addEventListener('click', function () {
            positions.clear();
            saveLayout();
            state.fitted = false;
            draw();
        });
        root.querySelector('.arg-zoom-in').addEventListener('click', function () {
            zoom(1.15, viewport.clientWidth / 2, viewport.clientHeight / 2);
        });
        root.querySelector('.arg-zoom-out').addEventListener('click', function () {
            zoom(1 / 1.15, viewport.clientWidth / 2, viewport.clientHeight / 2);
        });

        function moveNode(id, dx, dy) {
            var p = scene.positions[id];
            if (!p) return;
            var point = { x: p.x + dx, y: p.y + dy };
            positions.set(id, point);
            scene.positions[id] = point;
            place(scene.cards.get(id), point);
            paint();
        }
        viewport.addEventListener('keydown', function (e) {
            var card = e.target.closest('.arg-node');
            if (!card || e.ctrlKey || e.altKey || e.metaKey) return;
            var step = e.shiftKey ? 32 : 8;
            var delta = { ArrowLeft: [-step, 0], ArrowRight: [step, 0], ArrowUp: [0, -step], ArrowDown: [0, step] }[e.key];
            if (!delta) return;
            e.preventDefault();
            moveNode(card.dataset.id, delta[0], delta[1]);
            saveLayout();
        });
        viewport.addEventListener('pointerdown', function (e) {
            if (drag || e.button !== 0) return;
            var card = e.target.closest('.arg-node');
            drag = { pointer: e.pointerId, id: card && card.dataset.id, x: e.clientX, y: e.clientY, moved: false };
            viewport.setPointerCapture(e.pointerId);
            if (card) card.classList.add('arg-dragging');
        });
        viewport.addEventListener('pointermove', function (e) {
            if (!drag || drag.pointer !== e.pointerId) return;
            var dx = e.clientX - drag.x, dy = e.clientY - drag.y;
            if (!dx && !dy) return;
            drag.x = e.clientX;
            drag.y = e.clientY;
            if (drag.id) {
                drag.moved = true;
                moveNode(drag.id, dx / state.scale, dy / state.scale);
            } else {
                state.manualView = true;
                state.panX += dx;
                state.panY += dy;
                applyTransform();
            }
        });
        function endDrag(e) {
            if (!drag || (e && drag.pointer !== e.pointerId)) return;
            var card = scene.cards.get(drag.id);
            if (card) card.classList.remove('arg-dragging');
            if (drag.moved) saveLayout();
            drag = null;
        }
        ['pointerup', 'pointercancel', 'lostpointercapture'].forEach(function (event) {
            viewport.addEventListener(event, endDrag);
        });
        viewport.addEventListener('wheel', function (e) {
            e.preventDefault();
            var bounds = viewport.getBoundingClientRect();
            zoom(e.deltaY < 0 ? 1.08 : 1 / 1.08, e.clientX - bounds.left, e.clientY - bounds.top);
        }, { passive: false });

        function syncFullscreen() {
            var active = document.fullscreenElement === root || !!expanded;
            full.textContent = active ? 'Exit full screen' : 'Full screen';
            full.setAttribute('aria-pressed', String(active));
            onResize();
        }
        // Embedded browsers may block native fullscreen. A modal still fills the window.
        function exitExpanded() {
            if (!expanded) return;
            host.appendChild(root);
            expanded.close();
            expanded.remove();
            expanded = null;
            full.focus({ preventScroll: true });
            syncFullscreen();
        }
        full.addEventListener('click', async function () {
            if (expanded) return exitExpanded();
            if (document.fullscreenElement === root) return document.exitFullscreen();
            if (document.fullscreenEnabled && root.requestFullscreen) {
                try { await root.requestFullscreen(); return; } catch (_) { /* use window mode */ }
            }
            if (state.destroyed) return;
            expanded = document.createElement('dialog');
            expanded.className = 'arg-expanded';
            expanded.setAttribute('aria-label', 'Full screen agent graph');
            expanded.addEventListener('cancel', function (e) { e.preventDefault(); exitExpanded(); });
            document.body.appendChild(expanded);
            expanded.appendChild(root);
            expanded.showModal();
            full.focus({ preventScroll: true });
            syncFullscreen();
        });
        document.addEventListener('fullscreenchange', syncFullscreen);

        function onResize() {
            if (state.destroyed) return;
            state.fitted = false;
            draw();
        }
        var observer = global.ResizeObserver && new ResizeObserver(onResize);
        if (observer) observer.observe(viewport);
        else window.addEventListener('resize', onResize);

        draw();

        return {
            setData: setData,
            fit: fit,
            destroy: function () {
                clearTimeout(expiryTimer);
                trace.destroy();
                state.destroyed = true;
                endDrag();
                if (observer) observer.disconnect();
                document.removeEventListener('fullscreenchange', syncFullscreen);
                exitExpanded();
                window.removeEventListener('resize', onResize);
                cancelAnimationFrame(state.raf);
                host.replaceChildren();
            }
        };
    }

    var ROLE_MAILBOXES = {
        director: 'Director',
        planner: 'Planner',
        project: 'Project agent',
        memory: 'Scene Memory agent',
        'scene-memory': 'Scene Memory agent',
        render: 'Render agent',
        'visual-critic': 'Visual critic',
        critic: 'Visual critic',
        editor: 'Editor agent',
        'audio-engineer': 'Audio Engineer',
        audio: 'Audio Engineer'
    };
    function roleSlug(node) {
        return node && node.config && node.config.role ? String(node.config.role) : '';
    }
    function isAudioLoop(node) {
        var role = roleSlug(node);
        return node && node.type === 'AgentLoop' && (role === 'audio-engineer' || role === 'audio');
    }
    function isDirectorLoop(node) {
        if (!node || node.type !== 'AgentLoop') return false;
        var role = roleSlug(node);
        return !role || role === 'director';
    }
    function canonicalFlowId(node) {
        if (!node) return '';
        if (node.type === 'ChatInput') return 'Human';
        if (node.type === 'Output') return 'Output';
        if (node.type === 'Capability') return (node.label && String(node.label).trim()) || node.id;
        if (node.type === 'AgentLoop') {
            var role = roleSlug(node);
            if (ROLE_MAILBOXES[role]) return ROLE_MAILBOXES[role];
            if (isDirectorLoop(node)) return 'Director';
        }
        return (node.label && String(node.label).trim()) || node.id;
    }
    function kindForFlowNode(node) {
        if (node.type === 'ChatInput') return 'human';
        if (node.type === 'Output') return 'output';
        if (node.type === 'LlmNode') return 'llm';
        if (node.type === 'Capability' && node.config && node.config.kind) return node.config.kind;
        return 'agent';
    }

    /** Convert scenario conversation-flow JSON into a live-graph snapshot (skeleton only). */
    function flowToSnapshot(flow) {
        var nodes = [];
        var edges = [];
        var layouts = {};
        var map = {};
        (flow && flow.nodes || []).forEach(function (n) {
            if (!n || !n.id) return;
            var id = canonicalFlowId(n);
            map[n.id] = id;
            nodes.push({
                id: id,
                kind: kindForFlowNode(n),
                detail: (n.type === 'Capability' && n.config && n.config.detail)
                    ? n.config.detail
                    : ((n.label && String(n.label).trim()) || n.type)
            });
        });
        (flow && flow.edges || []).forEach(function (e) {
            if (!e || !map[e.fromNodeId] || !map[e.toNodeId]) return;
            edges.push({
                from: map[e.fromNodeId],
                to: map[e.toNodeId],
                operation: e.mode || 'sequential',
                outcome: 'defined',
                count: 0
            });
        });
        var rawLayouts = flow && flow.ui && flow.ui.nodeLayouts;
        if (rawLayouts) {
            Object.keys(rawLayouts).forEach(function (flowId) {
                if (!map[flowId]) return;
                layouts[map[flowId]] = rawLayouts[flowId];
            });
        }
        return { nodes: nodes, edges: edges, activeCalls: [], flow: flow || null, layouts: layouts };
    }

    /** @deprecated Use flowToSnapshot — kept for older callers that still pass topology docs. */
    function definitionToSnapshot(definition) {
        if (definition && definition.nodes && definition.nodes[0] && definition.nodes[0].type)
            return flowToSnapshot(definition);
        var nodes = (definition && definition.nodes || []).filter(function (n) { return n && n.id && n.kind !== 'model'; })
            .map(function (n) { return { id: n.id, kind: n.kind || 'agent', detail: n.detail }; });
        var edges = (definition && definition.edges || []).filter(function (e) { return e && e.from && e.to; })
            .map(function (e) { return { from: e.from, to: e.to, operation: e.intent || 'defined', outcome: 'defined', count: 0 }; });
        return { nodes: nodes, edges: edges, activeCalls: [], definition: definition || null };
    }

    /**
     * Polls graph + events for one scenario run and keeps a viewer updated.
     * opts.scenarioUrl — when set, empty/new runs show the conversation-flow skeleton.
     * opts.topologyUrl — legacy alias ignored when scenarioUrl is set.
     */
    function mountLive(host, getRunId, opts) {
        opts = opts || {};
        var viewer = create(host, opts);
        var cursor = 0;
        var busy = false;
        var timer = 0;
        var lastRun = null;
        var loaded = false;
        var stopped = false;
        var skeleton = null;
        var scenarioUrl = opts.scenarioUrl || null;

        async function api(url) {
            var response = await fetch(url);
            var data = await response.json().catch(function () { return {}; });
            if (!response.ok) throw new Error(data.error || data.detail || 'Could not load the agent graph.');
            return data;
        }

        async function ensureSkeleton() {
            if (skeleton) return skeleton;
            if (scenarioUrl) {
                var scenario = await api(scenarioUrl);
                skeleton = flowToSnapshot(scenario.flow || scenario.Flow || null);
                return skeleton;
            }
            if (opts.topologyUrl) {
                skeleton = definitionToSnapshot(await api(opts.topologyUrl));
                return skeleton;
            }
            return null;
        }

        async function poll() {
            if (busy) return;
            var id = typeof getRunId === 'function' ? getRunId() : getRunId;
            busy = true;
            try {
                if (!id) {
                    lastRun = null;
                    cursor = 0;
                    var def = await ensureSkeleton();
                    viewer.setData(def || { nodes: [], edges: [], activeCalls: [] }, [], { replaceEvents: true });
                    if (opts.onStatus) opts.onStatus(null);
                    return;
                }
                var reset = id !== lastRun;
                if (reset) { lastRun = id; cursor = 0; loaded = false; }
                var graph = await api('/api/agent-runs/' + encodeURIComponent(id) + '/graph');
                var events = [], after = cursor, page;
                do {
                    page = await api('/api/agent-runs/' + encodeURIComponent(id) + '/events?after=' + after);
                    if (stopped || id !== (typeof getRunId === 'function' ? getRunId() : getRunId)) return;
                    events.push(...page);
                    if (!page.length || page.at(-1).sequence <= after) break;
                    after = page.at(-1).sequence;
                } while (page.length === 200 && events.length < 2000);
                viewer.setData(graph, events, { replaceEvents: !loaded });
                loaded = true;
                cursor = after;
                if (opts.onStatus) opts.onStatus(null);
            } catch (err) {
                if (opts.onStatus) opts.onStatus(err);
            } finally {
                busy = false;
            }
        }

        poll();
        timer = setInterval(poll, opts.intervalMs || 2000);
        var onVis = function () { if (!document.hidden) poll(); };
        document.addEventListener('visibilitychange', onVis);

        return {
            // Drop cached skeleton so flow edits show up after save/refresh.
            refresh: function () { skeleton = null; return poll(); },
            destroy: function () {
                stopped = true;
                clearInterval(timer);
                document.removeEventListener('visibilitychange', onVis);
                viewer.destroy();
            }
        };
    }

    global.AgctorAgentRunGraph = {
        create: create,
        mountLive: mountLive,
        label: label,
        buildTopology: buildTopology,
        flowToSnapshot: flowToSnapshot,
        definitionToSnapshot: definitionToSnapshot
    };
})(window);
