// WinNotch's full screen music view: everything on the page. Immersive.cs sends the song (title,
// cover, lyrics, where it is, the spectrum) and shows the window; this draws it and asks for
// what the user does (play, seek, close...).
//
//   Background  the cover, shrunk to a few dozen pixels, softened and brightened, sampled by a
//               WebGL shader through a slowly flowing warp at two scales turning against each
//               other: the cover's own colors, moving like ink in water. Drawn small and
//               stretched (it's all soft), with a fine grain over it so the gradients don't band.
//   Column      the lyrics beside the cover. Each line rides a spring; when the line changes,
//               the lines start moving one after another from the top (a short delay each), so
//               the column ripples up. The line being sung is full white and lights up word by
//               word under a soft edge; the others are dim, slightly smaller, and more out of
//               focus the further they are. A long gap shows three breathing dots.
//   Flow        one line at a time: each word waits small and blurred, springs into place,
//               larger and glowing, as it's sung, and settles; the line leaves blown out of focus.
//   Vinyl       the column, beside a record turning under a tone arm (which lifts off when
//               paused); the cover is its label.
//   Karaoke     two lines taking turns, one flush left and the next flush right, the one being
//               sung filling with the cover's color from the left, word by word.
//   Cinema      the cover itself becomes a film frame at 2.39:1 between black bars: the camera
//               drifting slowly over it, soft focus, a film grade, halation and grain. The
//               lyrics are subtitles, a title card fades in and out as a song starts, the
//               timeline runs along the frame's bottom edge and the controls sit in the bar.
//   Poster      the line set huge and flush left, words rising in as they're sung, on the
//               background turned two-tone in the cover's color; the line's number behind.
//
// Flow, Karaoke, Cinema and Poster need lyrics; without them the view is the Column one.
//
// Lyrics only time whole lines: the words are timed by spreading the line over about how long
// singing it takes, the last word held a little longer.

'use strict';
(() => {
    const $ = id => document.getElementById(id);
    const host = window.chrome && window.chrome.webview;
    const post = m => { if (host) host.postMessage(JSON.stringify(m)); };
    window.addEventListener('error', e => post({ type: 'log', msg: 'page error: ' + e.message + ' (' + e.lineno + ':' + e.colno + ')' }));

    const clamp = (x, a = 0, b = 1) => Math.min(b, Math.max(a, x));
    const lerp = (a, b, t) => a + (b - a) * t;
    const smooth = (a, b, x) => { const t = clamp((x - a) / (b - a)); return t * t * (3 - 2 * t); };
    const easeInOut = x => x < .5 ? 4 * x * x * x : 1 - Math.pow(-2 * x + 2, 3) / 2;
    const easeOut = x => 1 - Math.pow(1 - x, 3);
    const wallNow = () => performance.now() / 1000;
    const rnd = seed => { const x = Math.sin(seed * 12.9898 + 78.233) * 43758.5453; return x - Math.floor(x); };

    const stage = $('stage'), art = $('art'), meta = $('meta'), bar = $('bar'), buttons = $('buttons'), vis = $('vis');
    const lyrics = $('lyrics'), col = $('col'), flowBox = $('flowBox'), flowNext = $('flowNext'), corner = $('corner'), veil = $('veil');
    const scene = $('scene'), bgCanvas = $('bg');
    const disc = $('disc'), arm = $('arm'), kara = $('kara'), subs = $('subs'), poster = $('poster'), pnum = $('pnum');
    const looksEl = $('looks'), bLook = $('bLook'), card = $('card');

    /// The looks, in the order L goes through them (the same as LyricLook in Immersive.cs).
    const LOOKS = [
        ['Column', 'Lyrics beside the cover'],
        ['Flow', 'One line at a time'],
        ['Vinyl', 'A record turning'],
        ['Karaoke', 'Two lines, filled as sung'],
        ['Cinema', 'Subtitles between bars'],
        ['Poster', 'Huge type, two tones'],
    ];
    // Without lyrics these show the cover and controls instead (Cinema and Poster set the
    // title in their place).
    const NEEDS_LYRICS = { Flow: true, Karaoke: true };

    // The lyrics are shown a touch before their time: it reads better.
    const LEAD = 0.18;

    const S = {
        mix: 0, mixV: 0, goal: 0, from: [0, 0, 0, 0], radius: 0, hiddenSent: true, prime: true,
        look: 'Column', mode: 'Column', vis: 'Off', looksOpen: false,
        spin: 0, spinV: 0, tone: 0, film: 0, cardAt: -100,
        track: null, accent: [70, 155, 255], light: [190, 215, 255],
        pos: 0, posAt: 0, playing: false, rate: 1, dur: 0, seek: null,
        bands: new Float32Array(64), wave: null, bass: 0,
        moved: 0, idle: false, drag: false, dragFrac: 0,
        W: innerWidth, H: innerHeight, u: 1, dpr: devicePixelRatio || 1,
        cur: -1, inter: null,
    };
    const songTime = () => S.pos + (S.playing ? (wallNow() - S.posAt) * S.rate : 0);

    // MARK: Springs

    const spring = x => ({ x, v: 0, t: x, k: 170, c: 26, m: 1 });
    function stepSpring(s, dt) {
        if (s.x === s.t && s.v === 0) return;
        let left = dt;
        while (left > 1e-6) {
            const d = Math.min(1 / 240, left);
            const a = (-s.k * (s.x - s.t) - s.c * s.v) / s.m;
            s.v += a * d;
            s.x += s.v * d;
            left -= d;
        }
        if (Math.abs(s.x - s.t) < 0.02 && Math.abs(s.v) < 0.02) { s.x = s.t; s.v = 0; }
    }

    // MARK: Lyrics: words and their times

    const isWide = x => (x >= 0x3040 && x <= 0x30FF) || (x >= 0x3400 && x <= 0x4DBF) || (x >= 0x4E00 && x <= 0x9FFF)
        || (x >= 0xF900 && x <= 0xFAFF) || (x >= 0xFF00 && x <= 0xFFEF);

    /// A line's words: Chinese and Japanese characters one each, other words with the space
    /// after them; punctuation stays with what it follows.
    function tokenize(text) {
        const parts = [];
        let word = '';
        const flush = () => { if (word) parts.push({ text: word, wide: false }); word = ''; };
        for (const ch of text) {
            const x = ch.codePointAt(0);
            const punct = (x >= 0x3000 && x <= 0x303F) || (x >= 0xFF01 && x <= 0xFF0F) || (x >= 0xFF1A && x <= 0xFF20) || ch === '…' || ch === '·';
            const last = parts[parts.length - 1];
            if (ch === ' ') {
                if (word) { word += ' '; flush(); }
                else if (last) last.text += ' ';
            } else if (punct || (!word && last && last.wide && ',.!?;:)]"\''.includes(ch))) {
                if (word) word += ch;
                else if (last) last.text += ch;
                else word += ch;
            } else if (isWide(x)) {
                flush();
                parts.push({ text: ch, wide: true });
            } else word += ch;
        }
        flush();
        if (!parts.length) parts.push({ text: '♪', wide: false });
        return parts;
    }

    /// Spreads the words over about how long singing the line takes: most of the time to the
    /// next line, unless that's a long gap (then about as long as reading it slowly).
    function timeLine(L, span) {
        let raw = 0, wide = false;
        for (const p of L.toks) { p.w = Math.max(0.5, p.text.trim().length); raw += p.w; wide = wide || p.wide; }
        const reading = Math.max(1, raw * (wide ? 0.3 : 0.075));
        const sing = Math.max(0.4, Math.min(span * 0.92, Math.max(reading * 1.1, Math.min(span * 0.8, reading * 2))));
        // The last sound is usually held.
        const last = L.toks[L.toks.length - 1];
        last.w *= L.toks.length > 1 ? 1.8 : 1;
        let weight = 0;
        for (const p of L.toks) weight += p.w;
        let at = 0;
        for (const p of L.toks) {
            p.s = L.start + sing * at / weight;
            at += p.w;
            p.e = L.start + sing * Math.min(1, at / weight);
        }
        L.end = L.start + sing;
    }

    /// Words timed one by one (from the lyrics file): [[start, end, text], …].
    function timedWords(list) {
        return list.map(w => ({ text: w[2], s: w[0], e: Math.max(w[1], w[0] + 0.02), wide: [...w[2]].some(ch => isWide(ch.codePointAt(0))) }));
    }

    /// The lines with words in them (blank ones only mark where the line before ends). Each is
    /// [time, text], or, timed word by word, [time, text, end, words, backing words, translation, duet].
    let LINES = [];
    function parseLyrics(lines) {
        const out = [];
        if (!lines) return out;
        for (let i = 0; i < lines.length; i++) {
            const raw = lines[i];
            const text = (raw[1] || '').trim();
            if (!text) continue;
            const start = raw[0];
            const next = i + 1 < lines.length ? lines[i + 1][0] : start + 8;
            const L = { start, next, text };
            if (raw[3] && raw[3].length) {
                L.timed = true;
                L.toks = timedWords(raw[3]);
                L.bg = raw[4] && raw[4].length ? timedWords(raw[4]) : null;
                L.tr = raw[5] || null;
                L.duet = !!raw[6];
                L.end = Math.max(raw[2] || 0, L.toks[L.toks.length - 1].e, L.bg ? L.bg[L.bg.length - 1].e : 0);
            } else {
                L.toks = tokenize(text);
                timeLine(L, Math.max(0.3, next - start));
            }
            out.push(L);
        }
        return out;
    }

    /// The time the words go by: lines change a touch early (LEAD), but words timed one by one
    /// light up when they're sung.
    const wordTime = (L, t) => L.timed ? t - LEAD + 0.03 : t;

    /// Which line is being sung (-1 before the first), and whether we're in a long gap between
    /// lines (an interlude: the dots show).
    function findLine(t) {
        let lo = 0, hi = LINES.length - 1, c = -1;
        while (lo <= hi) {
            const mid = (lo + hi) >> 1;
            if (LINES[mid].start <= t) { c = mid; lo = mid + 1; } else hi = mid - 1;
        }
        let inter = null;
        const next = LINES[c + 1];
        if (next) {
            const from = c >= 0 ? LINES[c].end + 0.5 : 0.5;
            const to = next.start - 0.35;
            if (to - from > 3 && t >= from && t < to) inter = { after: c, from, to };
        }
        S.cur = c;
        S.inter = inter;
    }

    // MARK: Column

    const C = { lines: [], key: undefined, lastT: 0, dirty: true, snap: true, font: 40, gap: 24, anchor: 300,
        offset: 0, wheelAt: 0, hover: false, dots: null, dotsY: spring(0), dotsShow: 0, dotsH: 40 };

    function buildColumn() {
        col.textContent = '';
        C.lines = LINES.map((L, i) => {
            const el = document.createElement('div');
            el.className = L.duet ? 'ln duet' : 'ln';
            const word = (p, parent) => {
                const s = document.createElement('span');
                s.className = p.wide ? 'w wide' : 'w';
                s.textContent = p.text;
                parent.appendChild(s);
                return { p, el: s, q: -1, emph: p.e - p.s >= 0.85 };
            };
            const words = L.toks.map(p => word(p, el));
            // The backing vocals smaller under the line, lit as they're sung; then the translation.
            if (L.bg) {
                const row = document.createElement('div');
                row.className = 'bgv';
                for (const p of L.bg) words.push(word(p, row));
                el.appendChild(row);
            }
            if (L.tr) {
                const tr = document.createElement('div');
                tr.className = 'tr';
                tr.textContent = L.tr;
                el.appendChild(tr);
            }
            el.addEventListener('click', () => seekTo(L.start - 0.05));
            col.appendChild(el);
            return { L, el, words, h: 60, pos: 0, y: spring(0), sc: spring(1), pend: null, on: false, blur: -1, seen: true, ty: NaN, ts: NaN };
        });
        const dots = document.createElement('div');
        dots.className = 'dots';
        dots.innerHTML = '<i></i><i></i><i></i>';
        col.appendChild(dots);
        C.dots = dots;
        C.key = undefined;
        C.dirty = true;
        C.snap = true;
        measureColumn();
    }

    function measureColumn() {
        col.style.fontSize = C.font + 'px';
        for (const l of C.lines) l.h = l.el.offsetHeight || C.font * 1.6;
        C.dotsH = C.dots ? C.dots.offsetHeight || C.font : C.font;
        C.dirty = true;
    }

    /// Where every line should go: the line being sung (or the dots) at the anchor, the rest
    /// stacked around it. With `stagger`, the lines in view take their turn, top first.
    function retargetColumn(stagger, wall, jumped) {
        const c = S.cur, inter = S.inter;
        let y = 0, dotsY = 0;
        for (let i = 0; i < C.lines.length; i++) {
            if (inter && i === inter.after + 1) { dotsY = y; y += C.dotsH + C.gap; }
            C.lines[i].pos = y;
            y += C.lines[i].h + C.gap;
        }
        if (inter && inter.after + 1 >= C.lines.length) dotsY = y;
        const focusY = inter ? dotsY : c >= 0 ? C.lines[c].pos : 0;
        const base = C.anchor - focusY + C.offset;

        // Quicker springs when the lines come quickly; slow and steady after a jump or a gap.
        let k = 90, damping = 15;
        if (stagger && !inter && c > 0 && !jumped) {
            const interval = clamp((LINES[c].start - LINES[c - 1].start) * 1000, 100, 800);
            const ratio = Math.pow(1 - (interval - 100) / 700, 0.2);
            k = 170 + ratio * 50;
            damping = Math.sqrt(k) * 2.2;
        }
        let delay = 0, step = stagger ? 0.05 : 0;
        for (let i = 0; i < C.lines.length; i++) {
            const l = C.lines[i];
            const target = base + l.pos;
            l.y.k = k; l.y.c = damping; l.y.m = 0.9;
            const active = i === c && !inter;
            let d;
            if (active) d = 0;
            else if (c < 0) d = i + 1;
            else d = i < c ? c - i + 1 : i - c;
            l.pend = { y: target, at: wall + delay, scale: active ? 1 : 0.97, blur: active ? 0 : Math.min(8, 0.6 + d * 0.9) };
            const inView = (target + l.h > -C.anchor && target < S.H * 1.1) || (l.y.x + l.h > 0 && l.y.x < S.H);
            if (inView && stagger) {
                delay += step;
                if (i >= c) step /= 1.05;
            }
            if (C.snap) { l.y.x = l.y.t = target; l.y.v = 0; }
        }
        C.dotsY.k = 120; C.dotsY.c = 22;
        C.dotsY.t = base + dotsY;
        if (C.snap) C.dotsY.x = C.dotsY.t;
        C.snap = false;
    }

    function setActive(l, on) {
        if (l.on === on) return;
        l.on = on;
        l.el.classList.toggle('on', on);
        for (const w of l.words) {
            w.q = -1;
            w.el.style.webkitMaskPosition = on ? '100% 0' : '0% 0';
            if (!on) { w.el.style.transform = ''; w.el.style.textShadow = ''; }
        }
    }

    function updateColumn(t, dt, wall) {
        if (!C.lines.length) return;
        const jumped = Math.abs(t - C.lastT) > 1.2 || t < C.lastT - 0.3;
        C.lastT = t;
        if (C.offset !== 0 && wall - C.wheelAt > 3) { C.offset = 0; C.dirty = true; }
        const key = S.cur + (S.inter ? 'i' : '');
        if (key !== C.key || C.dirty) {
            const stagger = !jumped && !C.dirty && C.key !== undefined;
            retargetColumn(stagger, wall, jumped);
            C.key = key;
            C.dirty = false;
            // Who's lit changes at once; where the lines are follows with the ripple.
            C.lines.forEach((l, i) => setActive(l, i === S.cur && !S.inter));
        }

        const H = S.H;
        for (const l of C.lines) {
            if (l.pend && wall >= l.pend.at) {
                l.y.t = l.pend.y;
                l.sc.t = l.pend.scale;
                l.sc.k = 100; l.sc.c = 25; l.sc.m = 2;
                if (l.blur !== l.pend.blur) {
                    l.blur = l.pend.blur;
                    const px = l.blur * C.font / 60;
                    l.el.style.filter = px > 0.05 ? 'blur(' + px.toFixed(2) + 'px)' : '';
                }
                l.pend = null;
            }
            stepSpring(l.y, dt);
            stepSpring(l.sc, dt);
            const seen = l.y.x + l.h * 1.1 > -40 && l.y.x < H + 40;
            if (seen !== l.seen) { l.seen = seen; l.el.style.visibility = seen ? '' : 'hidden'; }
            if (!seen) continue;
            if (!(Math.abs(l.y.x - l.ty) <= 0.05) || !(Math.abs(l.sc.x - l.ts) <= 0.0005)) {
                l.ty = l.y.x; l.ts = l.sc.x;
                l.el.style.transform = 'translate3d(0,' + l.y.x.toFixed(2) + 'px,0) scale(' + l.sc.x.toFixed(4) + ')';
            }
        }

        // The words of the line being sung: lit under a soft edge, lifted a little; a long
        // (held) word swells and glows.
        if (S.cur >= 0 && !S.inter) {
            const l = C.lines[S.cur];
            const lift = C.font * 0.06;
            const tw = wordTime(l.L, t);
            for (const w of l.words) {
                const q = clamp((tw - w.p.s) / Math.max(0.05, w.p.e - w.p.s));
                if (q === w.q) continue;
                w.q = q;
                w.el.style.webkitMaskPosition = ((1 - q) * 100).toFixed(2) + '% 0';
                let tf = 'translateY(' + (-lift * easeOut(q)).toFixed(2) + 'px)';
                if (w.emph) {
                    const e = Math.sin(Math.PI * q);
                    tf += ' scale(' + (1 + 0.07 * e).toFixed(4) + ')';
                    w.el.style.textShadow = e > 0.01 ? '0 0 ' + (C.font * 0.3).toFixed(1) + 'px rgba(255,255,255,' + (0.55 * e).toFixed(3) + ')' : '';
                }
                w.el.style.transform = tf;
            }
        }

        // The dots in a long gap.
        const inter = S.inter;
        C.dotsShow = lerp(C.dotsShow, inter ? 1 : 0, 1 - Math.exp(-dt * 10));
        stepSpring(C.dotsY, dt);
        if (C.dots) {
            if (C.dotsShow < 0.01 && !inter) { if (C.dots.style.opacity !== '0') C.dots.style.opacity = '0'; }
            else {
                const q = inter ? clamp((t - inter.from) / (inter.to - inter.from)) : 1;
                drawDots(C.dots, q, inter ? inter.to - t : 0, wall, C.dotsShow);
                C.dots.style.transform = 'translate3d(0,' + C.dotsY.x.toFixed(2) + 'px,0) scale(' + (C.dots.dotScale || 1).toFixed(4) + ')';
            }
        }
    }

    /// Three dots filling in turn over the gap, breathing, and swelling away as it ends.
    function drawDots(el, q, left, wall, show) {
        const kids = el.children;
        for (let i = 0; i < 3; i++) kids[i].style.opacity = (0.22 + 0.78 * smooth(i / 3, (i + 1) / 3, q)).toFixed(3);
        let scale = 1 + 0.06 * Math.sin(wall * Math.PI * 2 / 1.6);
        if (left < 0.6) scale *= 1 + 0.25 * (1 - left / 0.6);
        el.dotScale = scale * (0.6 + 0.4 * show);
        el.style.opacity = (show * (left < 0.6 ? clamp(left / 0.35) : 1)).toFixed(3);
    }

    col.addEventListener('mouseenter', () => { C.hover = true; col.classList.add('hover'); });
    col.addEventListener('mouseleave', () => { C.hover = false; col.classList.remove('hover'); });
    col.addEventListener('wheel', e => {
        C.offset = clamp(C.offset - e.deltaY * 0.8, -S.H * 6, S.H * 6);
        C.wheelAt = wallNow();
        C.dirty = true;
        e.preventDefault();
    }, { passive: false });

    // MARK: Flow

    const F = { key: null, el: null, words: [], dots: null, next: '' };

    function buildFlow(L, t) {
        const el = document.createElement('div');
        el.className = 'fl';
        const seed = Math.round(L.start * 1000);
        const align = ['center', 'center', 'flex-start', 'flex-end'][Math.floor(rnd(seed) * 4)];
        el.style.justifyContent = align;
        el.style.padding = (rnd(seed + 1) * 8).toFixed(1) + '% 0 ' + (rnd(seed + 2) * 8).toFixed(1) + '% 0';
        const u = S.u;
        const tw = wordTime(L, t);
        const word = (p, i, small) => {
            const s = document.createElement('span');
            s.className = small ? 'fw small' : 'fw';
            s.textContent = p.text;
            s.style.margin = p.wide ? '0 .05em' : '0 .15em';
            el.appendChild(s);
            const r = k => rnd(seed * 7 + i * 13 + k);
            const w = {
                p, el: s, L,
                scale: 1 + r(1) * 0.06, rot: (r(2) - 0.5) * 5, dx: (r(3) - 0.5) * 8 * u, dy: (r(4) - 0.5) * (small ? 10 : 22) * u,
                drift: (r(5) - 0.5) * 10,
                x: spring(0), y: spring(0), r: spring(0), s: spring(0.5), o: 0, b: 8, g: 0, state: '',
            };
            for (const sp of [w.x, w.y, w.r, w.s]) { sp.k = 200; sp.c = 20; sp.m = 1; }
            // Already sung when this line is shown (a jump): straight to where it would be.
            poseFlow(w, tw, true);
            return w;
        };
        F.words = L.toks.map((p, i) => word(p, i, false));
        // The backing vocals on a row of their own, smaller; the translation under all of it.
        const row = () => { const b = document.createElement('div'); b.className = 'fbr'; el.appendChild(b); };
        if (L.bg) {
            row();
            L.bg.forEach((p, i) => F.words.push(word(p, 100 + i, true)));
        }
        if (L.tr) {
            const tr = document.createElement('div');
            tr.className = 'ftr';
            tr.textContent = L.tr;
            tr.style.textAlign = align === 'flex-start' ? 'left' : align === 'flex-end' ? 'right' : 'center';
            el.appendChild(tr);
        }
        flowBox.appendChild(el);
        return el;
    }

    function poseFlow(w, t, snap) {
        const state = t < w.p.s - 0.08 ? 'wait' : t <= w.p.e + 0.05 ? 'on' : 'done';
        const u = S.u;
        let x, y, r, s, o, b, g;
        if (state === 'wait') { x = w.dx + Math.sin(w.dy) * 30 * u; y = w.dy + 40 * u; r = w.rot + 14; s = 0.55; o = 0; b = 9; g = 0; }
        else if (state === 'on') { x = w.dx; y = w.dy; r = w.rot; s = w.scale * 1.12; o = 1; b = 0; g = 1; }
        else { x = w.dx; y = w.dy; r = w.rot + w.drift; s = w.scale; o = 0.8; b = 0; g = 0; }
        w.x.t = x; w.y.t = y; w.r.t = r; w.s.t = s;
        w.ot = o; w.bt = b; w.gt = g;
        // Settling turns slowly; everything else springs.
        w.r.k = state === 'done' ? 6 : 200; w.r.c = state === 'done' ? 8 : 20;
        if (snap) {
            w.x.x = x; w.y.x = y; w.r.x = r; w.s.x = s; w.o = o; w.b = b; w.g = g;
        }
        w.state = state;
    }

    function updateFlow(t, dt, wall) {
        const c = S.cur, inter = S.inter;
        const key = inter ? 'i' + c : c >= 0 ? 'l' + c : 'none';
        if (key !== F.key) {
            if (F.el) {
                const old = F.el;
                old.classList.add('gone');
                setTimeout(() => old.remove(), 700);
            }
            F.el = null;
            F.words = [];
            F.dots = null;
            if (inter || c < 0) {
                if (inter || (LINES.length && LINES[0].start > 3)) {
                    const el = document.createElement('div');
                    el.className = 'fl';
                    const dots = document.createElement('div');
                    dots.className = 'dots';
                    dots.innerHTML = '<i></i><i></i><i></i>';
                    el.appendChild(dots);
                    flowBox.appendChild(el);
                    F.el = el;
                    F.dots = dots;
                }
            } else F.el = buildFlow(LINES[c], t);
            F.key = key;
            const next = LINES[inter ? inter.after + 1 : c + 1];
            const text = next ? next.text : '';
            if (text !== F.next) { F.next = text; flowNext.textContent = text; }
        }
        if (F.dots) {
            const q = inter ? clamp((t - inter.from) / (inter.to - inter.from)) : LINES.length ? clamp(t / Math.max(1, LINES[0].start - 0.35)) : 0;
            const to = inter ? inter.to : LINES.length ? LINES[0].start - 0.35 : 0;
            drawDots(F.dots, q, to - t, wall, 1);
            F.dots.style.transform = 'scale(' + F.dots.dotScale.toFixed(4) + ')';
            F.dots.style.fontSize = (C.font * 1.4) + 'px';
        }
        if (F.el && !F.dots) {
            const glow = 'rgba(' + S.light.join(',') + ',';
            for (const w of F.words) {
                poseFlow(w, wordTime(w.L, t), false);
                stepSpring(w.x, dt); stepSpring(w.y, dt); stepSpring(w.r, dt); stepSpring(w.s, dt);
                w.o = lerp(w.o, w.ot, 1 - Math.exp(-dt * (w.ot > w.o ? 16 : 5)));
                w.b = lerp(w.b, w.bt, 1 - Math.exp(-dt * 10));
                w.g = lerp(w.g, w.gt, 1 - Math.exp(-dt * (w.gt > w.g ? 12 : 3)));
                const st = w.el.style;
                st.transform = 'translate(' + w.x.x.toFixed(2) + 'px,' + w.y.x.toFixed(2) + 'px) rotate(' + w.r.x.toFixed(2) + 'deg) scale(' + w.s.x.toFixed(4) + ')';
                st.opacity = w.o.toFixed(3);
                st.filter = w.b > 0.25 ? 'blur(' + w.b.toFixed(2) + 'px)' : '';
                st.textShadow = w.g > 0.02 ? '0 0 ' + (F.font * 0.22).toFixed(1) + 'px ' + glow + (0.75 * w.g).toFixed(3) + '), 0 0 ' + (F.font * 0.6).toFixed(1) + 'px ' + glow + (0.4 * w.g).toFixed(3) + ')' : '';
            }
            // The whole line breathes.
            const b = Math.sin(wall * Math.PI * 2 / 7);
            F.el.style.transform = 'translateY(' + (b * 10 * S.u).toFixed(2) + 'px) scale(' + (1 + 0.006 * b).toFixed(4) + ')';
        }
    }

    const div = (cls, text) => { const d = document.createElement('div'); d.className = cls; if (text != null) d.textContent = text; return d; };
    const dotsEl = () => { const d = div('dots'); d.innerHTML = '<i></i><i></i><i></i>'; return d; };
    /// A new element shown with its class's transition: in at once at the 'new' state, then let go.
    const enter = el => { void el.offsetWidth; el.classList.remove('new'); };
    const leave = (el, ms) => { el.classList.add('gone'); setTimeout(() => el.remove(), ms); };

    // MARK: Karaoke

    /// Two slots: even lines on the left, odd on the right. The slots hold the line being sung
    /// (or next) and the one after; when a line is done, its slot takes the line after next.
    const K = { slots: [null, null], dots: null, font: 60, built: 0, hi: '' };

    function buildKara(i, side) {
        const L = LINES[i];
        const el = div('ks new ' + (side ? 'right' : 'left'));
        el.style.top = side ? '50%' : '4%';
        const kl = div('kl'), kb = div('kb'), kf = div('kf');
        const words = L.toks.map(p => { const s = document.createElement('span'); s.textContent = p.text; kb.appendChild(s); return { p, el: s, x: 0, w: 0 }; });
        kf.textContent = L.toks.map(p => p.text).join('');
        kl.appendChild(kb);
        kl.appendChild(kf);
        el.appendChild(kl);
        if (L.tr) el.appendChild(div('ktr', L.tr));
        kara.appendChild(el);
        // One line, shrunk to fit if it's longer than the screen is wide.
        const natural = kl.offsetWidth || 1, room = kara.clientWidth || natural;
        if (natural > room) kl.style.transform = 'scale(' + (room / natural).toFixed(4) + ')';
        for (const w of words) { w.x = w.el.offsetLeft; w.w = w.el.offsetWidth; }
        enter(el);
        return { i, L, el, kf, words, total: natural, px: -1 };
    }

    function updateKara(t, wall) {
        if (K.built !== K.font) { kara.textContent = ''; K.slots = [null, null]; K.dots = null; K.built = K.font; }
        const c = S.cur, inter = S.inter;
        const base = inter ? inter.after + 1 : Math.max(0, c);
        for (const i of [base, base + 1]) {
            if (i >= LINES.length) continue;
            const side = i % 2, s = K.slots[side];
            if (s && s.i === i) continue;
            if (s) leave(s.el, 600);
            K.slots[side] = buildKara(i, side);
        }
        // Filled up to where the singing is: whole words sung, the word being sung partly.
        for (const s of K.slots) {
            if (!s) continue;
            let px = 0;
            if (s.i < c || (s.i === c && !inter)) {
                const tw = wordTime(s.L, t);
                for (const w of s.words) {
                    if (tw >= w.p.e) { px = w.x + w.w; continue; }
                    if (tw > w.p.s) px = w.x + w.w * clamp((tw - w.p.s) / Math.max(0.05, w.p.e - w.p.s));
                    break;
                }
            }
            px = Math.round(px * 2) / 2;
            if (px !== s.px) { s.px = px; s.kf.style.clipPath = 'inset(0 ' + Math.max(0, s.total - px).toFixed(1) + 'px 0 0)'; }
        }
        // The fill in the cover's color.
        // The fill in the cover's color, vivid and light so it stands apart from the white.
        const fill = V.pal ? rgb(hsl(...V.pal[1])[0], 0.95, 0.7) : null, hi = fill ? css(fill, 1) : '';
        if (hi && hi !== K.hi) { K.hi = hi; kara.style.setProperty('--hi', hi); kara.style.setProperty('--glow', css(V.pal[1], 0.55)); }
        // Before the first line and in long gaps, the dots count down over the next line.
        const waiting = inter || (c < 0 && LINES.length && LINES[0].start > 3);
        if (waiting) {
            if (!K.dots) { K.dots = dotsEl(); K.dots.style.position = 'absolute'; kara.appendChild(K.dots); }
            const side = base % 2, d = K.dots;
            d.style.top = side ? '50%' : '4%';
            d.style.left = side ? 'auto' : '0';
            d.style.right = side ? '0' : 'auto';
            d.style.transformOrigin = side ? '100% 100%' : '0 100%';
            const from = inter ? inter.from : 0, to = inter ? inter.to : LINES[0].start - 0.35;
            drawDots(d, clamp((t - from) / Math.max(0.5, to - from)), to - t, wall, 1);
            d.style.transform = 'translateY(-100%) scale(' + d.dotScale.toFixed(4) + ')';
        } else if (K.dots) { K.dots.remove(); K.dots = null; }
    }

    // MARK: Cinema

    /// The line being sung as a subtitle (a note in a long gap), its words going from grey to
    /// white as they're sung, the translation under it.
    const SB = { key: null, el: null, words: [], font: 36 };

    /// A long list of artists cut to the first three and how many more.
    function shortArtists(text) {
        const parts = (text || '').split(/\s*(?:\/|、|,|，|;|&)\s*/).filter(Boolean);
        return parts.length > 3 ? parts.slice(0, 3).join(' / ') + '  +' + (parts.length - 3) : parts.join(' / ');
    }

    /// The title card: the song's title and artists in the middle of the picture, fading in
    /// when the look comes on or the song changes and away a few seconds later, as a film's
    /// opening titles do.
    function setCard(m) {
        card.children[0].textContent = m.title || '';
        card.children[2].textContent = shortArtists(m.artist);
    }
    let cardShown = -1;
    function updateCard(wall) {
        // Without lyrics there are no subtitles to make way for: the card stays.
        const k = wall - S.cardAt, stays = !LINES.length;
        const show = k < 0 ? 0 : smooth(0, 1.6, k) * (stays ? 1 : 1 - smooth(5.4, 7.2, k));
        const q = Math.round(show * 200) / 200;
        if (q === cardShown) return;
        cardShown = q;
        card.style.setProperty('--show', q.toFixed(3));
        card.style.transform = 'scale(' + (1.035 - 0.035 * smooth(0, stays ? 1.6 : 7.2, k)).toFixed(4) + ')';
        card.style.filter = q < 0.99 ? 'blur(' + ((1 - q) * 6 * S.u).toFixed(2) + 'px)' : '';
    }

    function updateSubs(t, wall) {
        updateCard(wall);
        const c = S.cur, inter = S.inter;
        const key = inter ? 'i' + inter.after : c >= 0 ? 'l' + c : 'none';
        if (key !== SB.key) {
            if (SB.el) leave(SB.el, 400);
            SB.el = null;
            SB.words = [];
            if (key !== 'none') {
                const el = div('sub new'), sl = div('sl');
                if (inter) sl.textContent = '♪';
                else {
                    const L = LINES[c];
                    SB.words = L.toks.map(p => { const s = document.createElement('span'); s.textContent = p.text; sl.appendChild(s); return { p, el: s, sung: false, L }; });
                }
                el.appendChild(sl);
                if (!inter && LINES[c].tr) el.appendChild(div('str', LINES[c].tr));
                subs.appendChild(el);
                enter(el);
                SB.el = el;
            }
            SB.key = key;
        }
        for (const w of SB.words) {
            const sung = wordTime(w.L, t) >= w.p.s;
            if (sung !== w.sung) { w.sung = sung; w.el.classList.toggle('sung', sung); }
        }
    }

    // MARK: Poster

    /// The line huge and flush left; each word waits faint and rises in as it's sung, the word
    /// being sung in the cover's color. A long line is set smaller until it fits.
    const P = { key: null, el: null, words: [], font: 118, num: '' };

    function updatePoster(t, wall) {
        const c = S.cur, inter = S.inter, bare = !LINES.length;
        const waiting = inter || (c < 0 && LINES.length && LINES[0].start > 3);
        const tr = S.track || {};
        const key = bare ? 't' + (tr.title || '') + '|' + (tr.artist || '') + '@' + P.font
            : inter ? 'i' + inter.after : c >= 0 ? 'l' + c + '@' + P.font : waiting ? 'w' : 'none';
        if (key !== P.key) {
            if (P.el) leave(P.el, 700);
            P.el = null;
            P.words = [];
            P.dots = null;
            if (bare) {
                // No lyrics: the title set as the line, the artists under it.
                const el = div('pl', tr.title || '');
                if (tr.artist) el.appendChild(div('ptr', shortArtists(tr.artist)));
                poster.appendChild(el);
                const room = poster.clientHeight;
                for (let k = 0, size = P.font; k < 6 && el.offsetHeight > room; k++) { size *= 0.85; el.style.fontSize = size.toFixed(1) + 'px'; }
                el.style.top = Math.max(0, (room - el.offsetHeight) * 0.42).toFixed(1) + 'px';
                enter(el);
                P.el = el;
            } else if (waiting) {
                const el = div('pl');
                P.dots = dotsEl();
                P.dots.style.fontSize = '.6em';
                P.dots.style.position = 'static';
                el.appendChild(P.dots);
                poster.appendChild(el);
                P.el = el;
            } else if (c >= 0) {
                const L = LINES[c], el = div('pl');
                P.words = L.toks.map(p => { const s = document.createElement('span'); s.className = 'pw'; s.textContent = p.text; el.appendChild(s); return { p, el: s, L, q: -1, hot: null }; });
                if (L.tr) el.appendChild(div('ptr', L.tr));
                poster.appendChild(el);
                const room = poster.clientHeight;
                for (let k = 0, size = P.font; k < 6 && el.offsetHeight > room; k++) { size *= 0.85; el.style.fontSize = size.toFixed(1) + 'px'; }
                // A little above the middle of the space.
                el.style.top = Math.max(0, (room - el.offsetHeight) * 0.42).toFixed(1) + 'px';
                P.el = el;
            }
            P.key = key;
            const num = bare ? '' : c >= 0 ? String(c + 1).padStart(2, '0') : '00';
            if (num !== P.num) { P.num = num; pnum.textContent = num; }
        }
        if (P.dots) {
            const from = inter ? inter.from : 0, to = inter ? inter.to : LINES[0].start - 0.35;
            drawDots(P.dots, clamp((t - from) / Math.max(0.5, to - from)), to - t, wall, 1);
            P.dots.style.transform = 'scale(' + P.dots.dotScale.toFixed(4) + ')';
            P.dots.style.transformOrigin = '0 50%';
        }
        const hi = V.pal ? css(V.pal[1], 1) : '#fff';
        for (const w of P.words) {
            const tw = wordTime(w.L, t);
            const q = Math.round(easeOut(clamp((tw - w.p.s + 0.05) / 0.32)) * 100) / 100;
            const hot = tw >= w.p.s - 0.05 && tw < w.p.e + 0.05 ? hi : '';
            if (q !== w.q) {
                w.q = q;
                w.el.style.opacity = (0.12 + 0.88 * q).toFixed(2);
                w.el.style.transform = q >= 1 ? '' : 'translateY(' + ((1 - q) * 0.2).toFixed(3) + 'em)';
            }
            if (hot !== w.hot) { w.hot = hot; w.el.style.color = hot; w.el.style.transition = 'color .35s ease'; }
        }
    }

    // MARK: Background

    const BG = (() => {
        const cv = $('bg');
        const gl = cv.getContext('webgl', { alpha: false, antialias: false, depth: false, stencil: false, premultipliedAlpha: false, powerPreference: 'high-performance' });
        const none = { draw() {}, setSource() {}, resize() {} };
        if (!gl) { post({ type: 'log', msg: 'no WebGL' }); return none; }
        const vs = 'attribute vec2 p; varying vec2 v; void main() { v = p * 0.5 + 0.5; gl_Position = vec4(p, 0.0, 1.0); }';
        const fs = `
precision highp float;
varying vec2 v;
uniform sampler2D uNew, uOld, uHiNew, uHiOld;
uniform float uMix, uT, uWall, uBass, uAspect, uTone, uFilm;
uniform vec3 uLo, uHi;
float hash(vec2 p) { p = fract(p * vec2(234.34, 435.345)); p += dot(p, p + 34.23); return fract(p.x * p.y); }
float noise(vec2 p) {
    vec2 i = floor(p), f = fract(p);
    vec2 u = f * f * (3.0 - 2.0 * f);
    return mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), u.x), mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), u.x), u.y);
}
float fbm(vec2 p) {
    float s = 0.0, a = 0.5;
    for (int i = 0; i < 4; i++) { s += a * noise(p); p = p * 2.02 + vec2(17.1, 9.3); a *= 0.5; }
    return s;
}
mat2 turn(float a) { float c = cos(a), s = sin(a); return mat2(c, -s, s, c); }
vec3 cover(vec2 q) { return mix(texture2D(uOld, q).rgb, texture2D(uNew, q).rgb, uMix); }
vec3 sharp(vec2 q) { return mix(texture2D(uHiOld, q).rgb, texture2D(uHiNew, q).rgb, uMix); }
float grainHash(vec2 p) { return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453); }
vec3 flow();

// Cinema: the cover itself as a film frame. It fills the width, the camera slowly drifting over
// it and pushing in, the frame weaving a hair; soft focus that falls off toward the top and
// bottom, a film grade (a little less color, more contrast, cool shadows and warm highlights),
// warm halation around the bright parts, a deep vignette, the lower third darker for the
// subtitles, and grain and a faint flicker at 24 frames a second.
vec3 film() {
    float t = uT, f24 = floor(uWall * 24.0);
    vec2 p = (v - 0.5) * vec2(uAspect, 1.0);
    float zoom = (0.88 + 0.04 * sin(t * 0.017)) / max(uAspect, 1.2) * (1.0 - uBass * 0.012);
    vec2 center = vec2(0.5 + 0.035 * sin(t * 0.011), 0.5 + 0.16 * sin(t * 0.0075 + 1.3));
    vec2 weave = (vec2(grainHash(vec2(f24, 1.7)), grainHash(vec2(f24, 8.3))) - 0.5) * 0.0006;
    vec2 q = p * zoom * vec2(1.0, -1.0) + center + weave;
    float r = mix(0.0016, 0.0065, smoothstep(0.16, 0.5, abs(v.y - 0.5)));
    vec3 f = sharp(q) * 0.2;
    for (int i = 0; i < 8; i++) {
        float a = float(i) * 0.785398 + 0.39;
        f += sharp(q + vec2(cos(a), sin(a)) * r) * 0.1;
    }
    float l = dot(f, vec3(0.299, 0.587, 0.114));
    f = mix(vec3(l), f, 0.84);
    f = mix(f, f * f * (3.0 - 2.0 * f), 0.5);
    l = dot(f, vec3(0.299, 0.587, 0.114));
    f += mix(vec3(-0.018, 0.008, 0.03), vec3(0.035, 0.012, -0.022), smoothstep(0.2, 0.8, l));
    f += max(cover(q) - 0.6, 0.0) * vec3(1.0, 0.55, 0.38) * 0.5;
    f = f * (0.6 + uBass * 0.05) + 0.016;
    f *= mix(0.68, 1.0, smoothstep(0.08, 0.46, v.y));
    f *= mix(1.0, 0.45, smoothstep(0.3, 0.92, length((v - 0.5) * vec2(1.0, 1.3))));
    f += (grainHash(gl_FragCoord.xy + mod(f24, 61.0) * vec2(17.3, 31.7)) - 0.5) * 0.05 * (1.15 - l);
    f *= 1.0 + (grainHash(vec2(f24, 4.2)) - 0.5) * 0.016;
    return max(f, 0.0);
}

void main() {
    vec3 c = uFilm < 0.999 ? flow() : vec3(0.0);
    if (uFilm > 0.001) c = mix(c, film(), uFilm);
    gl_FragColor = vec4(c, 1.0);
}

vec3 flow() {
    vec2 p = (v - 0.5) * vec2(uAspect, 1.0);
    float t = uT;
    // A slow flowing warp, then the cover sampled through it at two scales turning against each other.
    vec2 w = vec2(fbm(p * 1.4 + vec2(t * 0.045, -t * 0.03)), fbm(p * 1.4 + vec2(4.7 - t * 0.035, 1.9 + t * 0.05)));
    vec2 q = p + (w - 0.5) * 1.5;
    float zoom = 0.95 - uBass * 0.1;
    vec3 a = cover(turn(t * 0.05) * q * zoom + 0.5);
    vec3 b = cover(turn(-t * 0.037 + 2.4) * (q * 1.35 + vec2(0.31, -0.17)) * zoom + 0.5);
    float m = smoothstep(0.25, 0.75, fbm(q * 1.3 - vec2(t * 0.025, t * 0.018)));
    vec3 c = mix(a, b, m);
    // Kept dark enough for white text on top, the bright parts brought down most; a little
    // more color, so darkened colors stay rich instead of going muddy.
    float l = dot(c, vec3(0.299, 0.587, 0.114));
    float keep = min(1.0, 0.46 / (0.08 + l));
    c *= keep;
    // Yellows darkened go olive; toward amber instead, as a dim warm light looks.
    float yellow = smoothstep(0.02, 0.25, min(c.r, c.g) - c.b) * (1.0 - keep);
    c.g = mix(c.g, min(c.g, c.r * 0.62), clamp(yellow * 2.2, 0.0, 1.0));
    float l2 = dot(c, vec3(0.299, 0.587, 0.114));
    c = max(vec3(0.0), mix(vec3(l2), c, 1.25));
    c *= 0.86 + uBass * 0.16;
    // Poster: two tones of the cover's color, the flow still moving through them.
    float lt = dot(c, vec3(0.299, 0.587, 0.114));
    c = mix(c, mix(uLo, uHi, smoothstep(0.03, 0.45, lt)), uTone);
    float d = length((v - 0.5) * vec2(1.0, 0.85));
    c *= mix(1.0, 0.62, smoothstep(0.3, 0.85, d));
    return c;
}`;
        const shader = (type, src) => {
            const s = gl.createShader(type);
            gl.shaderSource(s, src);
            gl.compileShader(s);
            if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) post({ type: 'log', msg: 'shader: ' + gl.getShaderInfoLog(s) });
            return s;
        };
        const prog = gl.createProgram();
        gl.attachShader(prog, shader(gl.VERTEX_SHADER, vs));
        gl.attachShader(prog, shader(gl.FRAGMENT_SHADER, fs));
        gl.linkProgram(prog);
        gl.useProgram(prog);
        const buf = gl.createBuffer();
        gl.bindBuffer(gl.ARRAY_BUFFER, buf);
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 3, -1, -1, 3]), gl.STATIC_DRAW);
        const loc = gl.getAttribLocation(prog, 'p');
        gl.enableVertexAttribArray(loc);
        gl.vertexAttribPointer(loc, 2, gl.FLOAT, false, 0, 0);
        const U = {};
        for (const n of ['uNew', 'uOld', 'uHiNew', 'uHiOld', 'uMix', 'uT', 'uWall', 'uBass', 'uAspect', 'uTone', 'uFilm', 'uLo', 'uHi']) U[n] = gl.getUniformLocation(prog, n);
        gl.uniform1i(U.uNew, 0);
        gl.uniform1i(U.uOld, 1);
        gl.uniform1i(U.uHiNew, 2);
        gl.uniform1i(U.uHiOld, 3);

        const N = 64;
        const texture = canvas => {
            const tex = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D, tex);
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, gl.RGBA, gl.UNSIGNED_BYTE, canvas);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.MIRRORED_REPEAT);
            gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.MIRRORED_REPEAT);
            return tex;
        };
        /// The cover small, soft and lively; brightened if it's dark, so there's color to move.
        const prepare = (img, accent) => {
            const c = document.createElement('canvas');
            c.width = c.height = N;
            const x = c.getContext('2d', { willReadFrequently: true });
            if (img) {
                x.filter = 'blur(3px) saturate(140%)';
                const side = Math.min(img.naturalWidth, img.naturalHeight);
                x.drawImage(img, (img.naturalWidth - side) / 2, (img.naturalHeight - side) / 2, side, side, -10, -10, N + 20, N + 20);
                x.filter = 'none';
            } else {
                const [r, g, b] = accent;
                x.fillStyle = 'rgb(' + (r * 0.3 | 0) + ',' + (g * 0.3 | 0) + ',' + (b * 0.3 | 0) + ')';
                x.fillRect(0, 0, N, N);
                for (const [cx, cy, k] of [[0.25, 0.3, 1], [0.75, 0.7, 0.7], [0.7, 0.2, 0.45]]) {
                    const gr = x.createRadialGradient(cx * N, cy * N, 0, cx * N, cy * N, N * 0.55);
                    gr.addColorStop(0, 'rgba(' + r + ',' + g + ',' + b + ',' + k + ')');
                    gr.addColorStop(1, 'rgba(' + r + ',' + g + ',' + b + ',0)');
                    x.fillStyle = gr;
                    x.fillRect(0, 0, N, N);
                }
            }
            const data = x.getImageData(0, 0, N, N), px = data.data;
            let lum = 0;
            for (let i = 0; i < px.length; i += 4) lum += (0.299 * px[i] + 0.587 * px[i + 1] + 0.114 * px[i + 2]) / 255;
            lum /= N * N;
            const gain = clamp(0.4 / Math.max(0.02, lum), 0.85, 2.6);
            for (let i = 0; i < px.length; i += 4) {
                px[i] = Math.min(255, px[i] * gain); px[i + 1] = Math.min(255, px[i + 1] * gain); px[i + 2] = Math.min(255, px[i + 2] * gain); px[i + 3] = 255;
            }
            x.putImageData(data, 0, 0);
            return c;
        };
        /// The cover as it is (square, up to 1024 pixels), for Cinema's film frame.
        const prepareSharp = img => {
            const side = Math.min(img.naturalWidth, img.naturalHeight), n = Math.max(64, Math.min(1024, side));
            const c = document.createElement('canvas');
            c.width = c.height = n;
            const x = c.getContext('2d');
            x.imageSmoothingQuality = 'high';
            x.drawImage(img, (img.naturalWidth - side) / 2, (img.naturalHeight - side) / 2, side, side, 0, 0, n, n);
            return c;
        };
        let texNew = texture(prepare(null, [40, 60, 90])), texOld = texNew, hiNew = texNew, hiOld = texNew, mixAt = -10, serial = 0;
        const swap = (canvas, sharpCanvas) => {
            if (texOld !== texNew) gl.deleteTexture(texOld);
            if (hiOld !== hiNew && hiOld !== texOld && hiOld !== texNew) gl.deleteTexture(hiOld);
            hiOld = hiNew;
            hiNew = sharpCanvas ? texture(sharpCanvas) : null;
            texOld = texNew;
            texNew = texture(canvas);
            if (!hiNew) hiNew = texNew;
            // Cross-fade only what's on screen; a cover that came while hidden is simply there.
            mixAt = S.mix > 0 ? wallNow() : -10;
            S.prime = true;
        };
        return {
            setSource(url, accent) {
                const mine = ++serial;
                S.palGoal = accentPalette(accent);
                if (!url) { swap(prepare(null, accent)); return; }
                const img = new Image();
                img.src = url;
                img.decode().then(() => {
                    if (mine !== serial) return;
                    S.palGoal = coverPalette(img, accent);
                    swap(prepare(img, accent), prepareSharp(img));
                }, () => { if (mine === serial) swap(prepare(null, accent)); });
            },
            /// A quarter of the screen's pixels is plenty for the soft flow; the film frame
            /// has detail, so it gets more.
            resize() {
                const k = S.film > 0.01 ? 1.6 : 4;
                const w = Math.max(64, Math.round(S.W * S.dpr / k)), h = Math.max(36, Math.round(S.H * S.dpr / k));
                if (cv.width !== w || cv.height !== h) { cv.width = w; cv.height = h; }
            },
            draw(t, bass, wall) {
                gl.viewport(0, 0, cv.width, cv.height);
                gl.activeTexture(gl.TEXTURE0); gl.bindTexture(gl.TEXTURE_2D, texNew);
                gl.activeTexture(gl.TEXTURE1); gl.bindTexture(gl.TEXTURE_2D, texOld);
                gl.activeTexture(gl.TEXTURE2); gl.bindTexture(gl.TEXTURE_2D, hiNew);
                gl.activeTexture(gl.TEXTURE3); gl.bindTexture(gl.TEXTURE_2D, hiOld);
                gl.uniform1f(U.uMix, easeInOut(clamp((wall - mixAt) / 1.4)));
                gl.uniform1f(U.uT, t);
                gl.uniform1f(U.uWall, wall % 1000);
                gl.uniform1f(U.uFilm, S.film);
                gl.uniform1f(U.uBass, bass);
                gl.uniform1f(U.uAspect, cv.width / cv.height);
                gl.uniform1f(U.uTone, S.tone);
                if (S.tone > 0.001) {
                    // From the cover's strongest color: a deep shade and a near-black one.
                    const [h, s] = hsl(...(V.pal ? V.pal[1] : S.accent));
                    const hi = rgb(h, Math.min(s, 0.75), 0.3), lo = rgb((h + 350) % 360, Math.min(s, 0.6), 0.06);
                    gl.uniform3f(U.uHi, hi[0] / 255, hi[1] / 255, hi[2] / 255);
                    gl.uniform3f(U.uLo, lo[0] / 255, lo[1] / 255, lo[2] / 255);
                }
                gl.drawArrays(gl.TRIANGLES, 0, 3);
            },
        };
    })();

    // A fine grain over everything: breaks the smooth gradients' banding.
    (() => {
        const c = document.createElement('canvas');
        c.width = c.height = 160;
        const x = c.getContext('2d');
        const d = x.createImageData(160, 160);
        for (let i = 0; i < d.data.length; i += 4) {
            const g = 128 + (Math.random() - 0.5) * 255;
            d.data[i] = d.data[i + 1] = d.data[i + 2] = g;
            d.data[i + 3] = 255;
        }
        x.putImageData(d, 0, 0);
        $('grain').style.backgroundImage = 'url(' + c.toDataURL() + ')';
    })();

    // MARK: The song's colors

    /// RGB (0..255) to hue (0..360), saturation and lightness (0..1), and back.
    function hsl(r, g, b) {
        r /= 255; g /= 255; b /= 255;
        const max = Math.max(r, g, b), min = Math.min(r, g, b), l = (max + min) / 2, d = max - min;
        if (d < 1e-6) return [0, 0, l];
        const s = d / (1 - Math.abs(2 * l - 1));
        let h = max === r ? (g - b) / d + (g < b ? 6 : 0) : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
        return [h * 60, s, l];
    }
    function rgb(h, s, l) {
        const k = n => (n + h / 30) % 12, a = s * Math.min(l, 1 - l);
        const f = n => l - a * Math.max(-1, Math.min(k(n) - 3, 9 - k(n), 1));
        return [Math.round(f(0) * 255), Math.round(f(8) * 255), Math.round(f(4) * 255)];
    }
    /// A color made to glow on the dark background: its own hue, vivid and light.
    const glowing = (h, s) => rgb(h, clamp(Math.max(s, 0.55), 0, 0.92), 0.7);

    /// Three colors for the visualizer, from the cover: its strongest hues (by how much of the
    /// cover is that hue, vivid and not dark), the strongest in the middle.
    function coverPalette(img, accent) {
        const N = 48, c = document.createElement('canvas');
        c.width = c.height = N;
        const x = c.getContext('2d', { willReadFrequently: true });
        x.drawImage(img, 0, 0, N, N);
        const px = x.getImageData(0, 0, N, N).data;
        const bins = Array.from({ length: 24 }, () => ({ w: 0, x: 0, y: 0, s: 0 }));
        for (let i = 0; i < px.length; i += 4) {
            const [h, s, l] = hsl(px[i], px[i + 1], px[i + 2]);
            if (s < 0.15 || l < 0.12 || l > 0.95) continue;
            const w = s * (1 - Math.abs(l - 0.55) * 1.2);
            if (w <= 0) continue;
            const bin = bins[Math.floor(h / 15) % 24];
            bin.w += w; bin.x += Math.cos(h * Math.PI / 180) * w; bin.y += Math.sin(h * Math.PI / 180) * w; bin.s += s * w;
        }
        const picked = [];
        const order = bins.map((b, i) => i).sort((a, b) => bins[b].w - bins[a].w);
        const total = bins.reduce((t, b) => t + b.w, 0);
        for (const i of order) {
            const b = bins[i];
            if (b.w < total * 0.04 || picked.length === 3) break;
            const h = (Math.atan2(b.y, b.x) * 180 / Math.PI + 360) % 360;
            if (picked.some(p => Math.min(Math.abs(p[0] - h), 360 - Math.abs(p[0] - h)) < 35)) continue;
            picked.push([h, b.s / b.w]);
        }
        if (!picked.length) return accentPalette(accent);
        // Too few hues of its own: its neighbours on the color wheel.
        while (picked.length < 3) picked.push([(picked[0][0] + (picked.length === 1 ? 32 : -32) + 360) % 360, picked[0][1]]);
        return [picked[1], picked[0], picked[2]].map(([h, s]) => glowing(h, s));
    }

    function accentPalette(accent) {
        const [h, s] = hsl(...(accent || [70, 155, 255]));
        return [glowing((h + 330) % 360, s), glowing(h, s), glowing((h + 30) % 360, s)];
    }

    // MARK: Visualizer

    const V = { ctx: vis.getContext('2d'), w: 0, h: 0, drawn: false, wave: new Float32Array(256), pal: null };
    function bandAt(i, n) {
        if (n <= 1) return S.bands[0];
        const x = i * 63 / (n - 1), a = Math.floor(x), f = x - a;
        return lerp(S.bands[a], S.bands[Math.min(63, a + 1)], f);
    }
    /// The palette's color at x (0..1 across), greyed while paused.
    function palAt(x) {
        const p = V.pal, f = clamp(x) * 2, i = Math.min(1, Math.floor(f)), t = f - i;
        const c = [0, 1, 2].map(k => lerp(p[i][k], p[i + 1][k], t));
        return V.grey > 0 ? c.map(v => lerp(v, 150, V.grey)) : c;
    }
    const css = (c, a) => 'rgba(' + Math.round(c[0]) + ',' + Math.round(c[1]) + ',' + Math.round(c[2]) + ',' + a + ')';
    function across(ctx, w, a) {
        const gr = ctx.createLinearGradient(0, 0, w, 0);
        for (let k = 0; k <= 8; k++) gr.addColorStop(k / 8, css(palAt(k / 8), a));
        return gr;
    }

    function drawVis(dt) {
        const ctx = V.ctx, w = V.w, h = V.h, dpr = S.dpr;
        // The colors follow the song: eased to the new cover's over about a second.
        const goal = S.palGoal || accentPalette(S.accent);
        if (!V.pal) V.pal = goal.map(c => c.slice());
        const k = 1 - Math.exp(-dt * 3);
        for (let i = 0; i < 3; i++) for (let j = 0; j < 3; j++) V.pal[i][j] = lerp(V.pal[i][j], goal[i][j], k);
        V.grey = lerp(V.grey || 0, S.playing ? 0 : 0.55, 1 - Math.exp(-dt * 4));

        const on = S.vis !== 'Off' && S.track && S.track.has && w > 2 && h > 2;
        if (!on) { if (V.drawn) { ctx.clearRect(0, 0, vis.width, vis.height); V.drawn = false; } return; }
        V.drawn = true;
        ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
        ctx.clearRect(0, 0, w, h);
        const u = S.u;
        if (S.vis === 'Bars' || S.vis === 'Mirror') {
            const n = Math.max(12, Math.round(w / (13 * u))), cell = w / n, bw = cell * 0.56;
            for (let i = 0; i < n; i++) {
                const v = bandAt(i, n);
                const bh = Math.max(bw, v * h);
                const x = i * cell + (cell - bw) / 2, y = S.vis === 'Mirror' ? (h - bh) / 2 : h - bh;
                ctx.fillStyle = css(palAt((i + 0.5) / n), 0.92);
                ctx.beginPath();
                ctx.roundRect(x, y, bw, bh, bw / 2);
                ctx.fill();
            }
        } else if (S.vis === 'Wave') {
            const n = 48, pts = [];
            for (let i = 0; i < n; i++) pts.push([i / (n - 1) * w, h - Math.max(0.02, bandAt(i, n)) * h * 0.95]);
            ctx.beginPath();
            ctx.moveTo(0, h);
            ctx.lineTo(pts[0][0], pts[0][1]);
            for (let i = 1; i < n; i++) {
                const mx = (pts[i - 1][0] + pts[i][0]) / 2, my = (pts[i - 1][1] + pts[i][1]) / 2;
                ctx.quadraticCurveTo(pts[i - 1][0], pts[i - 1][1], mx, my);
            }
            ctx.lineTo(w, pts[n - 1][1]);
            ctx.lineTo(w, h);
            ctx.fillStyle = across(ctx, w, 0.8);
            ctx.fill();
            // Fading toward the bottom.
            ctx.globalCompositeOperation = 'destination-in';
            const fade = ctx.createLinearGradient(0, 0, 0, h);
            fade.addColorStop(0, 'rgba(0,0,0,1)');
            fade.addColorStop(1, 'rgba(0,0,0,0.08)');
            ctx.fillStyle = fade;
            ctx.fillRect(0, 0, w, h);
            ctx.globalCompositeOperation = 'source-over';
        } else if (S.vis === 'Dots') {
            const rows = 7, cell = h / rows, n = Math.max(8, Math.floor(w / cell)), rad = cell * 0.3, x0 = (w - n * cell) / 2;
            for (let i = 0; i < n; i++) {
                const lit = Math.round(bandAt(i, n) * rows), c = palAt((i + 0.5) / n);
                for (let j = 0; j < rows; j++) {
                    ctx.fillStyle = css(c, j < lit ? 0.92 : 0.1);
                    ctx.beginPath();
                    ctx.arc(x0 + (i + 0.5) * cell, h - (j + 0.5) * cell, rad, 0, Math.PI * 2);
                    ctx.fill();
                }
            }
        } else if (S.vis === 'Scope') {
            drawScope(ctx, w, h, u, dt);
        }
    }

    /// The oscilloscope: the held line from the host, eased from one to the next, drawn as a
    /// smooth curve that settles to the middle at both ends, with a soft glow under it.
    function drawScope(ctx, w, h, u, dt) {
        const src = S.wave, line = V.wave, n = line.length;
        const k = 1 - Math.exp(-dt * 22);
        for (let i = 0; i < n; i++) {
            const v = src ? src[Math.round(i * (src.length - 1) / (n - 1))] || 0 : 0;
            line[i] = lerp(line[i], v, k);
        }
        const mid = h / 2, amp = h * 0.42;
        const pts = new Array(n);
        for (let i = 0; i < n; i++) {
            const q = Math.min(i, n - 1 - i) / ((n - 1) * 0.14), edge = q >= 1 ? 1 : q * q * (3 - 2 * q);
            pts[i] = [i / (n - 1) * w, mid - line[i] * edge * amp];
        }
        const path = new Path2D();
        path.moveTo(pts[0][0], pts[0][1]);
        for (let i = 1; i < n - 1; i++) path.quadraticCurveTo(pts[i][0], pts[i][1], (pts[i][0] + pts[i + 1][0]) / 2, (pts[i][1] + pts[i + 1][1]) / 2);
        path.lineTo(pts[n - 1][0], pts[n - 1][1]);
        ctx.lineJoin = ctx.lineCap = 'round';
        ctx.strokeStyle = across(ctx, w, 0.16);
        ctx.lineWidth = 9 * u;
        ctx.stroke(path);
        ctx.strokeStyle = across(ctx, w, 0.32);
        ctx.lineWidth = 4.5 * u;
        ctx.stroke(path);
        ctx.strokeStyle = across(ctx, w, 0.95);
        ctx.lineWidth = 2 * u;
        ctx.stroke(path);
    }
    vis.addEventListener('click', () => post({ type: 'vis' }));

    // MARK: Layout

    const place = (el, x, y, w, h) => {
        el.style.left = x.toFixed(1) + 'px'; el.style.top = y.toFixed(1) + 'px';
        el.style.width = Math.max(0, w).toFixed(1) + 'px'; el.style.height = Math.max(0, h).toFixed(1) + 'px';
    };

    function layout() {
        const W = innerWidth, H = innerHeight;
        S.W = W; S.H = H; S.dpr = devicePixelRatio || 1;
        const u = Math.min(H / 900, W / 1440);
        S.u = u;
        document.documentElement.style.setProperty('--u', u + 'px');
        const has = !!(S.track && S.track.has), lyr = LINES.length > 0, visOn = S.vis !== 'Off';
        const mode = NEEDS_LYRICS[S.look] && !lyr ? 'Column' : S.look;
        if (mode === 'Cinema' && S.mode !== 'Cinema') S.cardAt = wallNow();
        S.mode = mode;
        for (const [name] of LOOKS) stage.classList.toggle(name.toLowerCase(), mode === name);
        stage.classList.toggle('none', !has);
        $('lookName').textContent = S.look;
        for (const b of looksEl.children) b.classList.toggle('on', b.dataset.look === S.look);
        corner.style.right = (36 * u) + 'px';
        corner.style.top = (30 * u) + 'px';
        looksEl.style.right = (36 * u) + 'px';
        looksEl.style.top = (30 * u + 48 * u) + 'px';
        bLook.style.display = has ? '' : 'none';
        if (!has) showLooks(false);

        const cw = Math.min(W, H * 2.0), x0 = (W - cw) / 2;
        titleW = 0;
        let vw, vh;
        // Where the looks that aren't showing wait (faded out), so they don't come from nowhere.
        place(kara, W * 0.08, H * 0.27, W * 0.84, H * 0.42);
        place(poster, W * 0.07, H * 0.21, W * 0.8, H * 0.5);
        place(pnum, W * 0.4, H * 0.08, W * 0.55, H * 0.5);
        place(subs, W * 0.1, H * 0.5, W * 0.8, H * 0.36);
        place(card, W * 0.1, H * 0.2, W * 0.8, H * 0.5);
        if (mode === 'Cinema') {
            // The picture at the widescreen 2.39:1 where the screen allows (just thin bars on an
            // ultrawide one). The title in the top bar; the timeline on the picture's bottom
            // edge, the times at its ends and the buttons between them in the bottom bar.
            const barH = Math.round(Math.max(H * 0.075, (H - W / 2.39) / 2, 54 * u)), y0 = H - barH, picH = H - 2 * barH;
            $('barTop').style.height = $('barBottom').style.height = barH + 'px';
            place(meta, W * 0.035, 0, W * 0.42, barH);
            place(art, W / 2 - 40 * u, barH + 20 * u, 80 * u, 80 * u);
            place(disc, W / 2 - 40 * u, barH + 20 * u, 80 * u, 80 * u);
            place(arm, W / 2 + 40 * u, barH, 16 * u, 80 * u);
            place(bar, 0, y0 - 9 * u, W, 18 * u);
            bar.style.setProperty('--timesTop', (9 * u + barH / 2 - 9 * u).toFixed(1) + 'px');
            const btnH = Math.min(42 * u, barH - 12 * u);
            place(buttons, W / 2 - 130 * u, y0 + (barH - btnH) / 2 + 2 * u, 260 * u, btnH);
            vw = 0;
            vh = 0;
            place(vis, W / 2, y0, 0, 0);
            place(subs, W * 0.1, barH, W * 0.8, picH * 0.915);
            place(card, W * 0.1, barH, W * 0.8, picH);
            place(lyrics, x0 + cw * 0.5, 0, cw * 0.44, H);
            place(flowBox, W * 0.08, H * 0.16, W * 0.84, H * 0.5);
            place(flowNext, W * 0.15, H * 0.69, W * 0.7, 40 * u);
        } else if (mode === 'Column' || mode === 'Vinyl') {
            const side = Math.round(Math.min(lyr ? 400 * u : 460 * u, H * (visOn ? 0.42 : 0.47)));
            const cx = lyr ? x0 + cw * 0.27 : W / 2;
            const metaH = 60 * u, barH = 36 * u, btnH = 64 * u;
            vh = visOn ? 70 * u : 0;
            const blockH = side + 30 * u + metaH + 16 * u + barH + 12 * u + btnH + (visOn ? 26 * u + vh : 0);
            let y = Math.round((H - blockH) / 2);
            const x = cx - side / 2;
            // Vinyl: the record where the cover was, the cover its label, the arm at its side.
            place(disc, x, y, side, side);
            place(arm, x + side * 0.86, y - side * 0.06, side * 0.2, side);
            if (mode === 'Vinyl') { const lab = Math.round(side * 0.36); place(art, x + (side - lab) / 2, y + (side - lab) / 2, lab, lab); }
            else place(art, x, y, side, side);
            y += side + 30 * u;
            place(meta, x, y, side, metaH); y += metaH + 16 * u;
            titleW = side;
            place(bar, x, y, side, barH); y += barH + 12 * u;
            place(buttons, x, y, side, btnH); y += btnH + 26 * u;
            vw = side;
            place(vis, x, y, vw, vh);
            place(lyrics, x0 + cw * 0.5, 0, cw * 0.44, H);
            place(flowBox, W * 0.1, H * 0.14, W * 0.8, H * 0.56);
            place(flowNext, W * 0.15, H * 0.72, W * 0.7, 40 * u);
        } else {
            const a = Math.round(84 * u);
            place(art, 44 * u, 40 * u, a, a);
            place(disc, 44 * u, 40 * u, a, a);
            place(arm, 44 * u + a, 40 * u, a * 0.2, a);
            place(meta, 44 * u + a + 20 * u, 40 * u, Math.min(560 * u, W * 0.34), a);
            const bw = Math.min(520 * u, W * 0.36), bottom = H - 34 * u;
            place(buttons, (W - bw) / 2, bottom - 60 * u, bw, 60 * u);
            place(bar, (W - bw) / 2, bottom - 60 * u - 10 * u - 36 * u, bw, 36 * u);
            vw = Math.min(W * 0.5, 900 * u);
            vh = visOn ? 64 * u : 0;
            place(vis, (W - vw) / 2, bottom - 60 * u - 10 * u - 36 * u - 22 * u - vh, vw, vh);
            place(lyrics, x0 + cw * 0.5, 0, cw * 0.44, H);
            place(flowBox, W * 0.08, H * 0.16, W * 0.84, H * 0.5);
            place(flowNext, W * 0.15, H * 0.69, W * 0.7, 40 * u);
        }
        V.w = vw; V.h = vh;
        vis.width = Math.max(1, Math.round(vw * S.dpr));
        vis.height = Math.max(1, Math.round(vh * S.dpr));

        C.font = Math.round(clamp(44 * u, 22, 90));
        C.gap = Math.round(C.font * 0.42);
        C.anchor = H * 0.33;
        F.font = Math.round(clamp(66 * u, 30, 130));
        flowBox.style.fontSize = F.font + 'px';
        K.font = Math.round(clamp(60 * u, 28, 120));
        kara.style.fontSize = K.font + 'px';
        SB.font = Math.round(clamp(40 * u, 19, 80));
        subs.style.fontSize = SB.font + 'px';
        P.font = Math.round(clamp(116 * u, 44, 230));
        poster.style.fontSize = P.font + 'px';
        pnum.style.fontSize = Math.round(clamp(300 * u, 120, 600)) + 'px';
        measureColumn();
        fitTitle();
        BG.resize();
    }
    /// Under the cover, a title a little too long is set smaller (down to three quarters)
    /// before it's cut. Measured against where the title is going, not where it's gliding.
    let titleW = 0;
    function fitTitle() {
        const el = $('title');
        el.style.fontSize = '';
        if (!titleW) return;
        const full = el.scrollWidth, box = el.clientWidth;
        // As wide as its box says nothing (it may be shorter): measured on its own then.
        let w = full;
        if (full <= box) { el.style.display = 'inline-block'; w = el.offsetWidth; el.style.display = ''; }
        if (w > titleW) el.style.fontSize = 'calc(var(--u) * ' + (25 * Math.max(0.75, (titleW - 1) / w)).toFixed(2) + ')';
    }
    addEventListener('resize', layout);
    if (document.fonts && document.fonts.ready) document.fonts.ready.then(() => { measureColumn(); });

    // MARK: The song

    const pics = art.querySelectorAll('.pic');
    let picOn = 0, coverUrl;
    function setCover(url) {
        if (url === coverUrl) return;
        coverUrl = url;
        const next = pics[1 - picOn];
        const show = () => { pics[picOn].classList.remove('on'); next.classList.add('on'); picOn = 1 - picOn; };
        if (!url) { next.style.backgroundImage = 'linear-gradient(135deg, rgba(255,255,255,.14), rgba(255,255,255,.04))'; show(); return; }
        // Decoded off the main thread first, so showing it costs no frame.
        const img = new Image();
        img.src = url;
        img.decode().then(() => { if (coverUrl === url) { next.style.backgroundImage = 'url("' + url + '")'; show(); } }, () => {});
    }

    function setTrack(m) {
        const before = S.track;
        S.track = m;
        $('title').textContent = m.title || '';
        fitTitle();
        $('artist').textContent = (m.artist || '') + (m.album && m.album !== m.title ? ' — ' + m.album : '');
        $('emptyBig').textContent = m.app && !m.has ? m.app : 'Nothing playing';
        if (!before || before.title !== m.title || before.artist !== m.artist) { setCard(m); S.cardAt = wallNow(); }
        $('bPrev').classList.toggle('off', !m.canPrev);
        $('bNext').classList.toggle('off', !m.canNext);
        $('bPlay').classList.toggle('off', !m.canPlay);
        $('track').style.pointerEvents = m.canSeek ? '' : 'none';
        const a = m.accent || [70, 155, 255];
        S.accent = a;
        S.light = a.map(c => Math.round(lerp(c, 255, 0.55)));
        if (!before || before.cover !== m.cover || String(before.accent) !== String(m.accent)) {
            setCover(m.cover);
            BG.setSource(m.cover, a);
        }
        if (!before || before.has !== m.has) layout();
    }

    function setLyrics(lines) {
        LINES = parseLyrics(lines);
        F.key = null;
        if (F.el) { F.el.remove(); F.el = null; }
        flowBox.textContent = '';
        F.next = '';
        flowNext.textContent = '';
        kara.textContent = ''; K.slots = [null, null]; K.dots = null;
        subs.textContent = ''; SB.key = null; SB.el = null; SB.words = [];
        poster.textContent = ''; P.key = null; P.el = null; P.words = []; P.dots = null;
        buildColumn();
        layout();
    }

    function tick(m) {
        const wall = wallNow();
        if (m.pos != null) {
            const playing = !!m.playing, guess = songTime();
            if (!playing || !S.playing || Math.abs(m.pos - guess) > 0.3) S.pos = m.pos;
            else S.pos = guess + (m.pos - guess) * 0.12;
            S.posAt = wall;
            S.playing = playing;
            S.rate = m.rate || 1;
            S.dur = m.dur || 0;
        } else S.playing = false;
        S.seek = m.seek != null ? m.seek : null;
        if (m.bands) for (let i = 0; i < 64; i++) S.bands[i] = m.bands[i] || 0;
        else S.bands.fill(0);
        S.wave = m.wave || null;
    }

    function setLook(look) {
        if (look === S.look) return;
        S.look = look;
        C.dirty = true;
        C.snap = true;
        layout();
    }

    function seekTo(t) {
        if (!S.track || !S.track.canSeek) return;
        t = Math.max(0, t);
        post({ type: 'seek', t });
        S.pos = t;
        S.posAt = wallNow();
    }

    // MARK: Controls

    const fmt = s => { s = Math.max(0, Math.floor(s)); return Math.floor(s / 60) + ':' + String(s % 60).padStart(2, '0'); };
    let playShown = null;
    function updateControls() {
        const dur = S.dur;
        let frac = dur > 0 ? songTime() / dur : 0;
        if (S.drag) frac = S.dragFrac;
        else if (S.seek != null) frac = S.seek;
        frac = clamp(frac);
        $('fill').style.width = (frac * 100).toFixed(3) + '%';
        $('tNow').textContent = dur > 0 ? fmt(frac * dur) : '';
        $('tLeft').textContent = dur > 0 ? '-' + fmt(dur - frac * dur) : '';
        if (playShown !== S.playing) {
            playShown = S.playing;
            $('playIcon').setAttribute('d', S.playing
                ? 'M7.2 4.5h2.6c.6 0 1 .4 1 1v13c0 .6-.4 1-1 1H7.2c-.6 0-1-.4-1-1v-13c0-.6.4-1 1-1zm7 0h2.6c.6 0 1 .4 1 1v13c0 .6-.4 1-1 1h-2.6c-.6 0-1-.4-1-1v-13c0-.6.4-1 1-1z'
                : 'M7 4.9v14.2c0 .9 1 1.4 1.7.9l11-7.1a1.1 1.1 0 0 0 0-1.8l-11-7.1C8 3.5 7 4 7 4.9z');
            stage.classList.toggle('playing', S.playing);
        }
        // Paused, the big cover steps back a little; on the record, it turns with it.
        const tf = S.mode === 'Vinyl' ? 'rotate(' + (S.spin % 360).toFixed(2) + 'deg)' : S.playing || S.mode !== 'Column' ? '' : 'scale(.88)';
        if (tf !== artShown) { artShown = tf; art.style.transform = tf; }
    }
    let artShown = null;

    $('bPlay').addEventListener('click', () => post({ type: 'toggle' }));
    $('bPrev').addEventListener('click', () => post({ type: 'prev' }));
    $('bNext').addEventListener('click', () => post({ type: 'next' }));
    // The looks, listed under their button.
    for (const [name, about] of LOOKS) {
        const b = document.createElement('button');
        b.dataset.look = name;
        b.appendChild(document.createElement('b')).textContent = name;
        b.appendChild(document.createElement('span')).textContent = about;
        looksEl.appendChild(b);
    }
    function showLooks(open) {
        S.looksOpen = open;
        looksEl.classList.toggle('open', open);
        bLook.classList.toggle('open', open);
    }
    bLook.addEventListener('click', () => showLooks(!S.looksOpen));
    looksEl.addEventListener('click', e => {
        const b = e.target.closest('button');
        if (!b) return;
        post({ type: 'look', look: b.dataset.look });
        showLooks(false);
    });
    addEventListener('pointerdown', e => { if (S.looksOpen && !e.target.closest('#looks, #bLook')) showLooks(false); }, true);
    $('bClose').addEventListener('click', () => post({ type: 'close' }));

    const trackEl = $('track');
    const fracAt = e => { const r = trackEl.getBoundingClientRect(); return clamp((e.clientX - r.left) / r.width); };
    trackEl.addEventListener('pointerdown', e => {
        S.drag = true;
        S.dragFrac = fracAt(e);
        trackEl.classList.add('drag');
        trackEl.setPointerCapture(e.pointerId);
    });
    trackEl.addEventListener('pointermove', e => { if (S.drag) S.dragFrac = fracAt(e); });
    const endDrag = e => {
        if (!S.drag) return;
        S.drag = false;
        trackEl.classList.remove('drag');
        if (S.dur > 0) seekTo(S.dragFrac * S.dur);
    };
    trackEl.addEventListener('pointerup', endDrag);
    trackEl.addEventListener('pointercancel', endDrag);

    stage.addEventListener('dblclick', e => {
        if (e.target.closest('button, .ln, #track, #vis, #looks')) return;
        post({ type: 'close' });
    });
    addEventListener('mousemove', () => {
        S.moved = wallNow();
        if (S.idle) { S.idle = false; document.body.classList.remove('idle'); }
    });
    addEventListener('keydown', e => {
        S.moved = wallNow();
        switch (e.key) {
            case 'Escape': if (S.looksOpen) showLooks(false); else post({ type: 'close' }); break;
            case ' ': post({ type: 'toggle' }); break;
            case 'ArrowLeft': post({ type: 'skip', d: -5 }); break;
            case 'ArrowRight': post({ type: 'skip', d: 5 }); break;
            case 'l': case 'L': post({ type: 'look' }); break;
            case 'v': case 'V': post({ type: 'vis' }); break;
            default: return;
        }
        e.preventDefault();
    });

    // MARK: Messages

    function receive(m) {
        switch (m.type) {
            case 'open':
                S.goal = 1;
                S.openAt = wallNow();
                if (m.from) S.from = m.from;
                if (m.radius != null) S.radius = m.radius;
                if (m.look) setLook(m.look);
                // Coming out of hiding: the look's background as it is, not still turning into
                // it (Cinema's sharper canvas would otherwise be resized while growing).
                if (S.mix <= 0) { S.film = S.mode === 'Cinema' ? 1 : 0; S.tone = S.mode === 'Poster' ? 1 : 0; BG.resize(); }
                S.cardAt = wallNow() + 0.5; // once out of the notch
                applyClip();
                // Out of the notch only once the page is back on screen: its first frames after
                // being hidden are slow to draw, and still the notch's size they don't show.
                if (S.mix <= 0) S.hold = 5;
                stage.style.visibility = 'visible';
                lastWall = wallNow(); // the first step from now, not from the last frame shown
                S.hiddenSent = false;
                S.moved = wallNow();
                break;
            case 'close':
                S.goal = 0;
                if (m.to) S.from = m.to;
                if (m.radius != null) S.radius = m.radius;
                lastWall = wallNow();
                S.idle = false;
                document.body.classList.remove('idle');
                showLooks(false);
                break;
            case 'look': setLook(m.look); break;
            case 'vis': S.vis = m.style; layout(); break;
            case 'track': setTrack(m); break;
            case 'lyrics': setLyrics(m.lines); break;
            case 'tick': tick(m); break;
        }
    }
    if (host) host.addEventListener('message', e => receive(e.data));

    // MARK: Every frame

    /// The stage as far out of the notch as it has grown: a rounded rectangle between the two.
    /// What's in it grows with it, from a little smaller, toward the notch; the background
    /// settles from a little larger; and the notch's black clears in the first half.
    function applyClip() {
        const e = clamp(S.mix), d = S.dpr;
        const W = S.W, H = S.H;
        const done = e >= 1;
        stage.classList.toggle('moving', !done);
        if (done) {
            stage.style.clipPath = 'none';
            scene.style.transform = bgCanvas.style.transform = '';
            veil.style.opacity = '0';
            return;
        }
        const l = lerp(S.from[0] / d, 0, e), t = lerp(S.from[1] / d, 0, e);
        const r = lerp((S.from[0] + S.from[2]) / d, W, e), b = lerp((S.from[1] + S.from[3]) / d, H, e);
        const rad = lerp(S.radius / d, 0, Math.pow(e, 0.7));
        stage.style.clipPath = 'inset(' + t.toFixed(2) + 'px ' + (W - r).toFixed(2) + 'px ' + (H - b).toFixed(2) + 'px ' + l.toFixed(2) + 'px round ' + rad.toFixed(2) + 'px)';
        const origin = ((S.from[0] + S.from[2] / 2) / d).toFixed(1) + 'px ' + ((S.from[1] + S.from[3] / 2) / d).toFixed(1) + 'px';
        scene.style.transformOrigin = bgCanvas.style.transformOrigin = origin;
        scene.style.transform = 'scale(' + lerp(0.84, 1, e).toFixed(4) + ')';
        bgCanvas.style.transform = 'scale(' + lerp(1.18, 1, e).toFixed(4) + ')';
        veil.style.opacity = (1 - smooth(0.04, 0.55, e)).toFixed(3);
    }

    /// Growing out of the notch, and back: a critically damped spring, so it moves at once,
    /// settles without a bump, and turns round smoothly if it's closed while still growing.
    function stepMix(dt) {
        const k = S.goal ? 140 : 210, c = 2 * Math.sqrt(k);
        let left = dt;
        while (left > 0) {
            const d = Math.min(1 / 240, left);
            S.mixV += (-k * (S.mix - S.goal) - c * S.mixV) * d;
            S.mix += S.mixV * d;
            left -= d;
        }
        if (Math.abs(S.mix - S.goal) < 0.0008 && Math.abs(S.mixV) < 0.02) { S.mix = S.goal; S.mixV = 0; }
    }

    let lastWall = wallNow(), bgT = 0;
    function frame() {
        requestAnimationFrame(frame);
        const wall = wallNow();
        const dt = Math.min(0.1, Math.max(0, wall - lastWall));
        lastWall = wall;

        // Growing out of the notch, and back.
        const before = S.mix;
        if (S.hold > 0 && S.goal) { S.hold--; (S.held || (S.held = [])).push(Math.round(dt * 1000)); }
        else if (S.mix !== S.goal || S.mixV) stepMix(dt);
        // How smoothly it went, in the log: frames, the slowest, and how many took over 20 ms.
        if (S.mix !== before) {
            if (!S.anim && S.goal) S.startedAfter = Math.round((wall - S.openAt) * 1000);
            (S.anim || (S.anim = [])).push(Math.round(dt * 1000));
        }
        else if (S.anim) {
            const a = S.anim;
            S.anim = null;
            post({ type: 'log', msg: (S.goal ? 'grew (from ' + S.startedAfter + ' ms after the page was told)' : 'shrank') + ' in ' + a.length + ' frames, slowest ' + Math.max(...a) + ' ms, '
                + a.filter(x => x > 20).length + ' over 20 ms' + (S.held ? ' (held ' + S.held.join(' ') + ')' : '') + ': ' + a.join(' ') });
            S.held = null;
        }
        if (S.mix <= 0 && S.goal === 0) {
            if (!S.hiddenSent) {
                stage.style.visibility = 'hidden';
                S.hiddenSent = true;
                // Two frames for the see-through page to reach the screen before the window goes.
                requestAnimationFrame(() => requestAnimationFrame(() => post({ type: 'hidden' })));
            }
            // While hidden, draw once after anything new so the first frames out of the notch
            // don't also pay for compiling the shader and uploading the cover.
            if (S.prime) { S.prime = false; BG.draw(bgT, S.bass, wall); drawVis(0); }
            return;
        }
        if (S.mix < 1 || before < 1) applyClip();

        const t = songTime() + LEAD;
        findLine(t);

        let bass = 0;
        for (let i = 1; i <= 6; i++) bass += S.bands[i];
        S.bass = lerp(S.bass, bass / 6, 1 - Math.exp(-dt * 12));
        bgT += dt * (S.playing ? 1 : 0.3);
        S.tone = lerp(S.tone, S.mode === 'Poster' ? 1 : 0, 1 - Math.exp(-dt * 3));
        if (Math.abs(S.tone - (S.mode === 'Poster' ? 1 : 0)) < 0.002) S.tone = S.mode === 'Poster' ? 1 : 0;
        const filmGoal = S.mode === 'Cinema' ? 1 : 0;
        S.film = lerp(S.film, filmGoal, 1 - Math.exp(-dt * 2.2));
        if (Math.abs(S.film - filmGoal) < 0.002) S.film = filmGoal;
        BG.resize();
        BG.draw(bgT, S.bass, wall);

        // The record: up to speed in about a second, slowing to a stop when paused (10 rpm,
        // calmer than a real one beside the lyrics).
        S.spinV = lerp(S.spinV, S.playing ? 1 : 0, 1 - Math.exp(-dt * (S.playing ? 2.5 : 1.6)));
        S.spin += dt * 60 * S.spinV;

        switch (S.mode) {
            case 'Flow': updateFlow(t, dt, wall); break;
            case 'Karaoke': updateKara(t, wall); break;
            case 'Cinema': updateSubs(t, wall); break;
            case 'Poster': updatePoster(t, wall); break;
            default: updateColumn(t, dt, wall);
        }
        updateControls();
        drawVis(dt);

        // The controls and pointer rest after a while without movement.
        if (!S.idle && S.mix >= 1 && wall - S.moved > 3 && !S.drag && !C.hover && !S.looksOpen) {
            S.idle = true;
            document.body.classList.add('idle');
        }
    }

    layout();
    requestAnimationFrame(frame);
    post({ type: 'ready' });
})();
