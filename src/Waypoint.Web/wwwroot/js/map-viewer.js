(function () {
    'use strict';

    const TAU = Math.PI * 2;

    function stateFor(canvas) {
        if (canvas.__waypointMap) return canvas.__waypointMap;
        const state = {
            canvas: canvas,
            ctx: canvas.getContext('2d'),
            map: null,
            markers: [],
            layers: { walkability: true, grid: false, markers: true, teleportLinks: false, monsterPacks: false, encounters: false, internalMarkers: false, allTiles: false },
            highlight: null,
            selected: null,
            dotNetRef: null,
            scale: 1,
            x: 0,
            y: 0,
            w: 0,
            h: 0,
            dpr: 1,
            walkBytes: new Uint8Array(0),
            walkWidth: 0,
            walkHeight: 0,
            walkCanvas: null,
            needsFit: true,
            drag: null,
            moved: false,
            resizeObserver: null,
            themeObserver: null
        };
        canvas.__waypointMap = state;

        canvas.addEventListener('pointerdown', function (e) {
            if (e.button !== 0) return;
            hideChoices(state);
            const p = point(state, e);
            state.drag = p;
            state.moved = false;
            try { canvas.setPointerCapture(e.pointerId); } catch (err) { }
            canvas.classList.add('dragging');
        });
        canvas.addEventListener('pointermove', function (e) {
            if (!state.drag) return;
            if ((e.buttons & 1) === 0) { endDrag(state, e); return; }
            const p = point(state, e);
            const dx = p.x - state.drag.x;
            const dy = p.y - state.drag.y;
            if (Math.abs(dx) + Math.abs(dy) > 1) state.moved = true;
            state.x += dx;
            state.y += dy;
            state.drag = p;
            draw(state);
        });
        canvas.addEventListener('pointerup', function (e) {
            if (!state.drag) return;
            const wasMoved = state.moved;
            const p = point(state, e);
            endDrag(state, e);
            if (!wasMoved) clicked(state, p);
        });
        canvas.addEventListener('pointercancel', function (e) { endDrag(state, e); });
        canvas.addEventListener('wheel', function (e) {
            if (!state.map) return;
            e.preventDefault();
            hideChoices(state);
            const p = point(state, e);
            const before = state.scale;
            state.scale = Math.min(100, Math.max(0.25, state.scale * Math.exp(-e.deltaY / 700)));
            state.x = p.x - (p.x - state.x) * state.scale / before;
            state.y = p.y - (p.y - state.y) * state.scale / before;
            draw(state);
        }, { passive: false });

        if (typeof ResizeObserver !== 'undefined') {
            state.resizeObserver = new ResizeObserver(function () { resize(state); });
            state.resizeObserver.observe(canvas);
        }
        if (typeof MutationObserver !== 'undefined') {
            state.themeObserver = new MutationObserver(function () {
                rebuildWalk(state);
                draw(state);
            });
            state.themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] });
        }
        return state;
    }

    function point(state, e) {
        const rect = state.canvas.getBoundingClientRect();
        return { x: e.clientX - rect.left, y: e.clientY - rect.top };
    }

    function endDrag(state, e) {
        state.drag = null;
        state.canvas.classList.remove('dragging');
        try { state.canvas.releasePointerCapture(e.pointerId); } catch (err) { }
    }

    function css(name, fallback) {
        const value = getComputedStyle(document.documentElement).getPropertyValue(name).trim();
        return value || fallback;
    }

    function palette() {
        return {
            bg: css('--bg', '#f3f5fa'),
            card: css('--card', '#ffffff'),
            border: css('--border-row', '#e8ecf5'),
            text: css('--text', '#1d2433'),
            muted: css('--text-secondary', '#6a748b'),
            accent: css('--accent', '#2b5bd7'),
            good: css('--good-text', '#196337'),
            warn: css('--warn-text', '#7a5311'),
            danger: css('--danger', '#b83535')
        };
    }

    function colorFor(token, colors) {
        switch (token) {
            case 'good': return colors.good;
            case 'warn': return colors.warn;
            case 'accent': return colors.accent;
            case 'danger': return colors.danger;
            case 'muted': return colors.muted;
            default: return colors.text;
        }
    }

    function colorRgb(value, fallback) {
        let text = (value || '').trim();
        if (/^#[0-9a-f]{3}$/i.test(text)) {
            text = '#' + text[1] + text[1] + text[2] + text[2] + text[3] + text[3];
        }
        const match = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(text);
        if (match) return [parseInt(match[1], 16), parseInt(match[2], 16), parseInt(match[3], 16)];
        return fallback;
    }

    function decodeBase64(text) {
        if (!text) return new Uint8Array(0);
        const binary = atob(text);
        const bytes = new Uint8Array(binary.length);
        for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
        return bytes;
    }

    function rebuildWalk(state) {
        if (!state.map || !state.walkWidth || !state.walkHeight) { state.walkCanvas = null; return; }
        const off = document.createElement('canvas');
        off.width = state.walkWidth;
        off.height = state.walkHeight;
        const ctx = off.getContext('2d');
        const image = ctx.createImageData(off.width, off.height);
        const data = image.data;
        const colors = palette();
        const open = colorRgb(colors.good, [25, 99, 55]);
        const closed = colorRgb(colors.card, [255, 255, 255]);
        const count = Math.min(state.walkBytes.length, state.walkWidth * state.walkHeight);
        for (let i = 0; i < off.width * off.height; i++) {
            const walkable = i < count && state.walkBytes[i] >= 2;
            const c = walkable ? open : closed;
            data[i * 4] = c[0];
            data[i * 4 + 1] = c[1];
            data[i * 4 + 2] = c[2];
            data[i * 4 + 3] = 255;
        }
        ctx.putImageData(image, 0, 0);
        state.walkCanvas = off;
    }

    function size(state) {
        const canvas = state.canvas;
        const rect = canvas.getBoundingClientRect();
        const width = Math.max(1, Math.round(rect.width || canvas.clientWidth || 0));
        const height = Math.max(1, Math.round(rect.height || canvas.clientHeight || 0));
        const dpr = window.devicePixelRatio || 1;
        if (canvas.width !== Math.round(width * dpr) || canvas.height !== Math.round(height * dpr)) {
            canvas.width = Math.round(width * dpr);
            canvas.height = Math.round(height * dpr);
        }
        state.w = width;
        state.h = height;
        state.dpr = dpr;
    }

    function resize(state) {
        const beforeW = state.w;
        const beforeH = state.h;
        size(state);
        if (!state.map) { draw(state); return; }
        if (state.needsFit || beforeW !== state.w || beforeH !== state.h) {
            state.needsFit = false;
            fit(state);
        }
        draw(state);
    }

    function fit(state) {
        const map = state.map;
        if (!map || state.w < 40 || state.h < 40) { state.needsFit = true; return; }
        const size = (map.width + map.height) / Math.SQRT2;
        if (size <= 0) return;
        state.scale = Math.min((state.w - 32) / size, (state.h - 32) / size);
        state.x = state.w / 2 + (map.height - map.width) * state.scale / (2 * Math.SQRT2);
        state.y = (state.h + size * state.scale) / 2;
    }

    function project(state, x, y) {
        const s = state.scale / Math.SQRT2;
        return [state.x + (x - y) * s, state.y - (x + y) * s];
    }

    function blankTile(path) {
        const name = String(path || '').split('/').pop().toLowerCase();
        return name === 'blank.tdt' || name === 'forced_blank.tdt' || name === 'black.tdt';
    }

    function draw(state) {
        const ctx = state.ctx;
        if (!ctx) return;
        const colors = palette();
        const w = state.w, h = state.h;
        ctx.setTransform(state.dpr, 0, 0, state.dpr, 0, 0);
        ctx.clearRect(0, 0, w, h);
        ctx.fillStyle = colors.bg;
        ctx.fillRect(0, 0, w, h);
        const map = state.map;
        if (!map || w < 2 || h < 2) return;
        const s = state.scale / Math.SQRT2;

        ctx.save();
        ctx.transform(s, -s, -s, -s, state.x, state.y);
        if (state.layers.walkability && state.walkCanvas) {
            ctx.imageSmoothingEnabled = false;
            ctx.drawImage(state.walkCanvas, 0, 0, map.width, map.height);
        } else {
            ctx.fillStyle = colors.card;
            ctx.fillRect(0, 0, map.width, map.height);
        }
        if (state.layers.grid) {
            ctx.strokeStyle = colors.border;
            ctx.lineWidth = 0.5 / Math.max(state.scale, 0.001);
            ctx.beginPath();
            for (let x = 0; x <= map.width; x++) { ctx.moveTo(x, 0); ctx.lineTo(x, map.height); }
            for (let y = 0; y <= map.height; y++) { ctx.moveTo(0, y); ctx.lineTo(map.width, y); }
            ctx.stroke();
        }
        if (state.highlight) {
            const tiles = map.tiles || [];
            ctx.fillStyle = colors.accent;
            ctx.globalAlpha = 0.55;
            for (let i = 0; i < tiles.length; i++) {
                if (String(tiles[i].path).toLowerCase() === String(state.highlight).toLowerCase()) {
                    ctx.fillRect(tiles[i].x, tiles[i].y, 1, 1);
                }
            }
            ctx.globalAlpha = 1;
        }
        ctx.restore();

        if (state.layers.teleportLinks && map.exits) {
            ctx.save();
            ctx.strokeStyle = colors.muted;
            ctx.lineWidth = 1.5;
            ctx.setLineDash([6, 4]);
            for (let i = 0; i < map.exits.length; i++) {
                const exit = map.exits[i];
                if (exit.kind !== 'Teleport' || exit.targetX == null || exit.targetY == null) continue;
                const from = project(state, exit.x / 23, exit.y / 23);
                const to = project(state, exit.targetX / 23, exit.targetY / 23);
                ctx.beginPath();
                ctx.moveTo(from[0], from[1]);
                ctx.lineTo(to[0], to[1]);
                ctx.stroke();
            }
            ctx.restore();
        }

        const markers = state.markers || [];
        for (let i = 0; i < markers.length; i++) {
            if (!isSelected(state, markers[i])) drawMarker(ctx, state, markers[i], false, colors);
        }
        if (state.selected) {
            for (let i = 0; i < markers.length; i++) {
                if (isSelected(state, markers[i])) { drawMarker(ctx, state, markers[i], true, colors); break; }
            }
        }

        if (state.choices && state.choices.markers) {
            // The HTML picker stays in place while the map is redrawn; keep it over the last click point.
        }
    }

    function isSelected(state, marker) {
        return !!state.selected && state.selected.kind === marker.kind && state.selected.index === marker.index;
    }

    function drawMarker(ctx, state, marker, selected, colors) {
        const at = project(state, marker.x / 23, marker.y / 23);
        const x = at[0], y = at[1];
        const color = colorFor(marker.brush, colors);
        if (selected) {
            ctx.beginPath();
            ctx.arc(x, y, 14, 0, TAU);
            ctx.strokeStyle = colors.text;
            ctx.lineWidth = 2.5;
            ctx.stroke();
        }
        ctx.beginPath();
        ctx.arc(x, y, 10, 0, TAU);
        ctx.fillStyle = colors.card;
        ctx.fill();
        if (marker.framed) {
            ctx.strokeStyle = color;
            ctx.lineWidth = 1.5;
            ctx.stroke();
        }
        drawIcon(ctx, marker.icon, x, y, color);
    }

    function drawIcon(ctx, icon, x, y, color) {
        ctx.save();
        ctx.translate(x, y);
        ctx.strokeStyle = color;
        ctx.fillStyle = color;
        ctx.lineWidth = 1.7;
        ctx.lineCap = 'round';
        ctx.lineJoin = 'round';
        ctx.beginPath();
        switch (icon) {
            case 'pin':
                ctx.moveTo(0, -7);
                ctx.bezierCurveTo(-4, -7, -6, -4, -6, -1);
                ctx.bezierCurveTo(-6, 3, 0, 8, 0, 8);
                ctx.bezierCurveTo(0, 8, 6, 3, 6, -1);
                ctx.bezierCurveTo(6, -4, 4, -7, 0, -7);
                ctx.stroke();
                ctx.beginPath();
                ctx.arc(0, -1, 2, 0, TAU);
                ctx.fill();
                break;
            case 'book':
                ctx.moveTo(0, -5);
                ctx.bezierCurveTo(-2, -7, -5, -6, -7, -5);
                ctx.lineTo(-7, 5);
                ctx.bezierCurveTo(-5, 4, -2, 4, 0, 6);
                ctx.bezierCurveTo(2, 4, 5, 4, 7, 5);
                ctx.lineTo(7, -5);
                ctx.bezierCurveTo(5, -6, 2, -7, 0, -5);
                ctx.stroke();
                ctx.beginPath();
                ctx.moveTo(0, -5);
                ctx.lineTo(0, 6);
                ctx.stroke();
                break;
            case 'user':
                ctx.beginPath();
                ctx.arc(0, -3, 3, 0, TAU);
                ctx.fill();
                ctx.beginPath();
                ctx.moveTo(-6, 7);
                ctx.bezierCurveTo(-6, 2, -3, 1, 0, 1);
                ctx.bezierCurveTo(3, 1, 6, 2, 6, 7);
                ctx.stroke();
                break;
            case 'skull':
                ctx.arc(0, -2, 5.5, Math.PI, 0);
                ctx.lineTo(4.5, 7);
                ctx.lineTo(-4.5, 7);
                ctx.closePath();
                ctx.stroke();
                ctx.beginPath();
                ctx.arc(-2.1, -1.5, 1.2, 0, TAU);
                ctx.arc(2.1, -1.5, 1.2, 0, TAU);
                ctx.fill();
                ctx.beginPath();
                ctx.moveTo(0, 0.5);
                ctx.lineTo(-1.2, 3);
                ctx.lineTo(1.2, 3);
                ctx.stroke();
                ctx.beginPath();
                ctx.moveTo(-2, 3.5); ctx.lineTo(-2, 6.5);
                ctx.moveTo(0, 3.5); ctx.lineTo(0, 6.5);
                ctx.moveTo(2, 3.5); ctx.lineTo(2, 6.5);
                ctx.stroke();
                break;
            case 'door':
                ctx.moveTo(-5, 7);
                ctx.lineTo(-5, -6);
                ctx.lineTo(3, -8);
                ctx.lineTo(3, 7);
                ctx.stroke();
                ctx.beginPath();
                ctx.arc(0.5, 0, 1.1, 0, TAU);
                ctx.fill();
                break;
            case 'swap':
                ctx.moveTo(-6, -3); ctx.lineTo(5, -3);
                ctx.moveTo(5, -3); ctx.lineTo(2, -6);
                ctx.moveTo(5, -3); ctx.lineTo(2, 0);
                ctx.moveTo(6, 3); ctx.lineTo(-5, 3);
                ctx.moveTo(-5, 3); ctx.lineTo(-2, 0);
                ctx.moveTo(-5, 3); ctx.lineTo(-2, 6);
                ctx.stroke();
                break;
            case 'group':
                ctx.arc(-4, -2, 2.5, 0, TAU);
                ctx.stroke();
                ctx.beginPath();
                ctx.arc(4, -2, 2.5, 0, TAU);
                ctx.stroke();
                ctx.beginPath();
                ctx.arc(0, 1, 3, 0, TAU);
                ctx.stroke();
                ctx.beginPath();
                ctx.moveTo(-7, 7);
                ctx.bezierCurveTo(-7, 4, -5, 3.5, -4, 3.5);
                ctx.moveTo(7, 7);
                ctx.bezierCurveTo(7, 4, 5, 3.5, 4, 3.5);
                ctx.stroke();
                break;
            case 'diamond':
                ctx.moveTo(0, -7);
                ctx.lineTo(7, 0);
                ctx.lineTo(0, 7);
                ctx.lineTo(-7, 0);
                ctx.closePath();
                ctx.stroke();
                ctx.beginPath();
                ctx.moveTo(0, -3);
                ctx.lineTo(3, 0);
                ctx.lineTo(0, 3);
                ctx.lineTo(-3, 0);
                ctx.closePath();
                ctx.stroke();
                break;
            case 'cube':
            default:
                ctx.moveTo(-6, -3);
                ctx.lineTo(0, -7);
                ctx.lineTo(6, -3);
                ctx.lineTo(6, 4);
                ctx.lineTo(0, 8);
                ctx.lineTo(-6, 4);
                ctx.closePath();
                ctx.stroke();
                ctx.beginPath();
                ctx.moveTo(-6, -3); ctx.lineTo(0, 1); ctx.lineTo(6, -3);
                ctx.moveTo(0, 1); ctx.lineTo(0, 8);
                ctx.stroke();
                break;
        }
        ctx.restore();
    }

    function clicked(state, p) {
        if (!state.map) return;
        hideChoices(state);
        const s = state.scale / Math.SQRT2;
        const a = (p.x - state.x) / s;
        const b = (state.y - p.y) / s;
        const worldX = (a + b) / 2;
        const worldY = (b - a) / 2;
        const radius = 12 / Math.max(state.scale, 0.001);
        const hits = [];
        const markers = state.markers || [];
        for (let i = markers.length - 1; i >= 0; i--) {
            const m = markers[i];
            const distance = Math.hypot(m.x / 23 - worldX, m.y / 23 - worldY);
            if (distance <= radius) hits.push({ marker: m, distance: distance });
        }
        hits.sort(function (l, r) { return l.distance - r.distance; });
        if (hits.length > 1) {
            showChoices(state, hits.map(function (h) { return h.marker; }), p.x, p.y);
            return;
        }
        if (hits.length === 1) {
            selectMarker(state, hits[0].marker);
            return;
        }
        state.selected = null;
        const tiles = state.map.tiles || [];
        const tx = Math.floor(worldX), ty = Math.floor(worldY);
        let tile = null;
        for (let i = 0; i < tiles.length; i++) {
            if (tiles[i].x === tx && tiles[i].y === ty) { tile = tiles[i]; break; }
        }
        if (!tile || blankTile(tile.path)) {
            state.highlight = null;
            draw(state);
            notify(state, 'TileFromCanvas', null, 0, 0);
            return;
        }
        state.highlight = tile.path;
        draw(state);
        notify(state, 'TileFromCanvas', tile.path, tile.x, tile.y);
    }

    function notify(state, method) {
        if (!state.dotNetRef) return;
        try {
            const args = Array.prototype.slice.call(arguments, 2);
            const result = state.dotNetRef.invokeMethodAsync.apply(state.dotNetRef, [method].concat(args));
            if (result && result.catch) result.catch(function () { });
        } catch (err) { }
    }

    function selectMarker(state, marker) {
        state.selected = { kind: marker.kind, index: marker.index };
        state.highlight = null;
        hideChoices(state);
        draw(state);
        if (state.dotNetRef) {
            try {
                const result = state.dotNetRef.invokeMethodAsync('MarkerFromCanvas', marker.kind, marker.index);
                if (result && result.catch) result.catch(function () { });
            } catch (err) { }
        }
    }

    function choicesBox(state) {
        const wrap = state.canvas.closest('.map-canvas-wrap');
        return wrap ? wrap.querySelector('.map-choices') : null;
    }

    function hideChoices(state) {
        state.choices = null;
        const box = choicesBox(state);
        if (box) { box.hidden = true; box.textContent = ''; }
    }

    function showChoices(state, markers, x, y) {
        const box = choicesBox(state);
        if (!box) return;
        box.textContent = '';
        box.hidden = false;
        box.style.left = Math.max(4, Math.min(state.w - 230, x)) + 'px';
        box.style.top = Math.max(4, Math.min(state.h - 40, y)) + 'px';
        markers.forEach(function (marker) {
            const button = document.createElement('button');
            button.type = 'button';
            button.className = 'map-choice';
            button.textContent = marker.caption || marker.label;
            button.title = marker.label + ' (' + marker.x + ', ' + marker.y + ')';
            button.addEventListener('click', function (e) {
                e.stopPropagation();
                selectMarker(state, marker);
            });
            box.appendChild(button);
        });
        state.choices = { markers: markers };
    }

    function normalizeLayers(layers) {
        const source = layers || {};
        return {
            walkability: source.walkability !== false,
            grid: source.grid === true,
            markers: source.markers !== false,
            teleportLinks: source.teleportLinks === true,
            monsterPacks: source.monsterPacks === true,
            encounters: source.encounters === true,
            internalMarkers: source.internalMarkers === true,
            allTiles: source.allTiles === true
        };
    }

    window.waypointMapSetMap = function (canvasId, map, markers, layers, dotNetRef) {
        const canvas = document.getElementById(canvasId);
        if (!canvas || !canvas.getContext) return;
        const state = stateFor(canvas);
        state.map = map || null;
        state.markers = markers || [];
        state.layers = normalizeLayers(layers);
        state.highlight = null;
        state.selected = null;
        state.dotNetRef = dotNetRef || null;
        hideChoices(state);
        if (state.map) {
            state.walkWidth = state.map.walkWidth || state.map.width || 0;
            state.walkHeight = state.map.walkHeight || state.map.height || 0;
            state.walkBytes = decodeBase64(state.map.walk || '');
            rebuildWalk(state);
            state.needsFit = true;
        } else {
            state.walkBytes = new Uint8Array(0);
            state.walkCanvas = null;
        }
        size(state);
        if (state.map) {
            if (state.w >= 40 && state.h >= 40) {
                state.needsFit = false;
                fit(state);
            }
        }
        draw(state);
    };

    window.waypointMapUpdate = function (canvasId, markers, layers, highlight, selectedKind, selectedIndex) {
        const canvas = document.getElementById(canvasId);
        if (!canvas || !canvas.__waypointMap) return;
        const state = canvas.__waypointMap;
        state.markers = markers || [];
        state.layers = normalizeLayers(layers);
        state.highlight = highlight || null;
        state.selected = selectedKind != null && selectedKind !== ''
            ? { kind: selectedKind, index: selectedIndex }
            : null;
        hideChoices(state);
        draw(state);
    };

    window.waypointMapCenterOn = function (canvasId, x, y) {
        const canvas = document.getElementById(canvasId);
        if (!canvas || !canvas.__waypointMap) return;
        const state = canvas.__waypointMap;
        if (!state.map || state.w < 40 || state.h < 40) return;
        const s = state.scale / Math.SQRT2;
        state.x = state.w / 2 - ((x - y) / 23) * s;
        state.y = state.h / 2 + ((x + y) / 23) * s;
        draw(state);
    };

    window.waypointMapFit = function (canvasId) {
        const canvas = document.getElementById(canvasId);
        if (!canvas || !canvas.__waypointMap) return;
        const state = canvas.__waypointMap;
        if (!state.map) return;
        fit(state);
        draw(state);
    };
})();
