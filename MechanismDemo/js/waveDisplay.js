// waveDisplay.js —— 波函数显示器 · 渲染内核（单帧渲染 / 页面级共享时钟调度）
//
// 坐标契约：
//   x 轴：屏幕每 PX_PER_PI px 显示 π 弧度（PX_PER_PI = 1600，可调；刻度间距 = PX_PER_PI px）
//   屏幕像素 px 对应的世界相位 ξ = phase + px · π/PX_PER_PI（phase = 屏幕左缘的世界相位，
//   phase 随时间增大 → 波形相对屏幕向左流动；相位每秒 +(20/PX_PER_PI)·π，
//   即波形在屏幕上的移动速度恒为 20px/s，与 PX_PER_PI 取值无关）
//   波形：y(x) = Σ A·sin(f·π·(x + 2b/(f·π)))，即相位 = f·π·x + 2b
//   （b 为相位参量：对应的 x 位移 = 2b/(f·π)；f 为输入频率，乘 π 后作为角频率）
//   多轨扩展：data 也可传 { tracks: { 键: {a,b,f}, … } } 一次绘制多条波形 —— 各轨分量列数
//   可不同、逐轨独立采样（密度按各自最高频率），颜色按主题调色板轮换（绘制序 = 键序）；
//   屏内可视范围（M 局部峰值）取各轨最大者，并入页面级共享 M 与其他屏同步
//   y 轴：范围 [-1.1M, +1.1M] 铺满画布高；M = 视口内采样 max|y|，
//   可由外部传入 mOverride 覆盖（页面级共享缩放在多显示器模式下使用）
(function (global) {
    'use strict';

    const PX_PER_PI = 1600;                     // 1600px : π（屏幕每 PX_PER_PI px 显示 π 弧度）
    const PHASE_PER_PX = Math.PI / PX_PER_PI;  // 每像素的世界相位增量
    const Y_MARGIN_RATIO = 1.1;                // y 范围 = ±1.1·M（上下各留 10% 余量）
    const FALLBACK_M = 1;                      // M=0 / 空数据时的回退基准，防除零
    const LABEL_MOD = 12;                     // 刻度标签每 12π 重置为 0（长时运行标签不无限增大）

    // —— 主题配色（亮/暗），绘制颜色随页面（系统）主题风格化 ——
    const THEMES = {
        light: {
            background: '#ffffff',
            centerLine: '#e8e8e8',
            tick: '#cccccc',
            tickLabel: '#666666'
        },
        dark: {
            background: '#1b1e24',
            centerLine: '#2a2e37',
            tick: '#3c414c',
            tickLabel: '#9aa2af'
        }
    };
    const DARK_QUERY = '(prefers-color-scheme: dark)';
    // 默认波形色：亮底深蓝、暗底亮蓝
    const WAVE_COLORS = { light: '#1a6bff', dark: '#5ea6ff' };

    // 多轨调色板（data.tracks 模式按轨序轮换；首色与单轨默认同色，主题亮/暗各一套协调色）
    const MULTI_COLORS = {
        light: ['#1a6bff', '#e0781f', '#1f9d55', '#a34fc9', '#b8a11f'],
        dark: ['#5ea6ff', '#ffab4e', '#5ed494', '#c77ce0', '#d9c24f']
    };

    // 解析主题：'light'/'dark' 直接生效；'auto'（缺省）跟随系统 prefers-color-scheme
    function resolveTheme(theme) {
        if (theme === 'light' || theme === 'dark') return theme;
        return (global.matchMedia && global.matchMedia(DARK_QUERY).matches) ? 'dark' : 'light';
    }

    // 归一化输入 { a, b, f, n }；三者长度不一致时以最短者为准
    function normalize(data) {
        const a = (data && data.a) || [];
        const b = (data && data.b) || [];
        const f = (data && data.f) || [];
        return { a: a, b: b, f: f, n: Math.min(a.length, b.length, f.length) };
    }

    // 整数 k → 刻度标签文本：0 / π / -π / 2π / -2π …
    function kLabel(k) {
        if (k === 0) return '0';
        if (k === 1) return 'π';
        if (k === -1) return '-π';
        return k + 'π';
    }

    // ============ 帧渲染：两阶段（sample 采样 / paint 绘制） ============
    // 阶段一 sampleFrame 只做数学采样（返回 { w, phase, ys, maxY, color }）；
    // 阶段二 paintFrame 按外部给定的 M 统一绘制 —— 调度器借此先汇总各显示器的
    // 局部 maxY 得到页面级 M，再统一绘制，保证同页所有显示器 y 尺度一致。
    // renderFrame 为二者组合的兼容入口（单帧直绘，mOverride 可选）。

    // —— 阶段一：亚像素采样 ——
    // y[s] = Σ a[k]·sin(f[k]·π·(ξ_s + 2·b[k]/(f[k]·π)))，ξ_s = phase + s·Δξ；f[k]=0 的分量无贡献
    // 采样密度：基线 2 点/px，随最高频率自适应（每周期 ≥16 点），封顶 32 点/px
    function sampleFrame(w, data, phase) {
        const d = normalize(data);
        const n = d.n;
        let fMax = 0;
        for (let k = 0; k < n; k++) if (d.f[k] > fMax) fMax = d.f[k];
        // 单周期屏幕宽度 = (2/f)·(PX_PER_PI/π) px ⇒ 16 点/周期所需密度 = 8·π·f/PX_PER_PI
        const subPerPx = Math.min(32, Math.max(2, (8 * Math.PI * fMax) / PX_PER_PI));
        const samples = Math.max(2, Math.ceil(w * subPerPx) + 1);
        const dx = w / (samples - 1);          // 采样点屏幕间距（CSS px）
        const dXi = dx * PHASE_PER_PX;         // 采样点世界相位增量

        const ys = new Float64Array(samples);
        let maxY = 0;
        let xi = phase;
        for (let s = 0; s < samples; s++, xi += dXi) {
            let y = 0;
            for (let k = 0; k < n; k++) {
                const fk = d.f[k];
                if (fk === 0) continue;      // f=0 分量无贡献（新公式含 1/(f·π)，需避免除零）
                y += d.a[k] * Math.sin(fk * Math.PI * (xi + 2 * d.b[k] / (fk * Math.PI)));
            }
            ys[s] = y;
            const ay = Math.abs(y);
            if (ay > maxY) maxY = ay;
        }
        return { w: w, phase: phase, ys: ys, maxY: maxY, color: d.color };
    }

    // 多轨采样分派：data 为 { tracks: { 键: {a,b,f}, … } }（多序列模式）时逐轨独立采样
    // （各轨分量列数可不同，采样密度按各自最高频率自适应）；
    // 返回 { multi: [{ ys, maxY }…], maxY: 各轨峰值最大者 } —— 多轨共同维护屏内可视范围；
    // 非 tracks 形态（单条 / null）原样走单轨 sampleFrame，保持既有路径零回归
    function sampleDisplays(w, data, phase) {
        if (!data || !data.tracks) return sampleFrame(w, data, phase);
        const keys = Object.keys(data.tracks);
        const multi = [];
        let maxY = 0;
        for (let i = 0; i < keys.length; i++) {
            const s = sampleFrame(w, data.tracks[keys[i]], phase);
            multi.push({ ys: s.ys, maxY: s.maxY });
            if (s.maxY > maxY) maxY = s.maxY;
        }
        return { w: w, phase: phase, multi: multi, maxY: maxY, color: null };
    }

    // —— 阶段二：绘制 ——
    // M 为调用方已决议的页面级基准（≤0 时内部回退 FALLBACK_M 防除零）；
    // ctx 需已按像素密度设置缩放变换（见 prepareCanvas），坐标/线宽/字号均以 CSS 像素表达。

    // 单条 y 采样列 → 画布曲线：中点二次贝塞尔拟合（采样点 P_s 作控制点、相邻中点作端点），
    // 亚像素采样密度下视觉等效光滑连续曲线，拟合削峰误差 < 1% 量级；各轨采样密度不同也适用
    function strokeCurve(ctx, w, ys, yCenter, scaleY) {
        const samples = ys.length;
        const dx = w / (samples - 1);
        ctx.beginPath();
        ctx.moveTo(0, yCenter - ys[0] * scaleY);
        for (let i = 1; i < samples - 1; i++) {
            const ctlY = yCenter - ys[i] * scaleY;
            const midX = (i + 0.5) * dx;
            const midY = yCenter - ((ys[i] + ys[i + 1]) / 2) * scaleY;
            ctx.quadraticCurveTo(i * dx, ctlY, midX, midY);
        }
        ctx.lineTo(w, yCenter - ys[samples - 1] * scaleY);
        ctx.stroke();
    }

    function paintFrame(ctx, w, h, s, M, theme) {
        const t = resolveTheme(theme);         // 当前主题：'light' | 'dark'
        const c = THEMES[t];                   // 当前主题配色
        const phase = s.phase;
        const m = (M > 0) ? M : FALLBACK_M;

        // 背景
        ctx.clearRect(0, 0, w, h);
        ctx.fillStyle = c.background;
        ctx.fillRect(0, 0, w, h);

        // —— y 方向映射：范围 [-1.1M, +1.1M] 铺满 [0, h] ——
        const scaleY = h / (2 * Y_MARGIN_RATIO * m);
        const yCenter = h / 2;

        // 中线 y = 0
        ctx.strokeStyle = c.centerLine;
        ctx.lineWidth = 1;
        ctx.beginPath();
        ctx.moveTo(0, yCenter);
        ctx.lineTo(w, yCenter);
        ctx.stroke();

        // 波形：单轨（含 color 覆盖）或多轨（调色板按轨序轮换、逐轨绘制）
        ctx.lineWidth = 1;
        if (s.multi) {
            const palette = MULTI_COLORS[t];
            for (let i = 0; i < s.multi.length; i++) {
                const tr = s.multi[i];
                ctx.strokeStyle = palette[i % palette.length];
                strokeCurve(ctx, w, tr.ys, yCenter, scaleY);
            }
        } else {
            ctx.strokeStyle = s.color || WAVE_COLORS[t];
            strokeCurve(ctx, w, s.ys, yCenter, scaleY);
        }

        // —— x 轴刻度：每 PX_PER_PI px 一个 kπ；kπ 的屏幕位置 = (k - phase/π)·PX_PER_PI ——
        const viewStartK = Math.floor(phase / Math.PI);                          // 视口左缘内的整 k
        const viewEndK = Math.ceil((phase + w * PHASE_PER_PX) / Math.PI);        // 视口右缘内的整 k
        ctx.strokeStyle = c.tick;
        ctx.fillStyle = c.tickLabel;
        ctx.font = '10px sans-serif';
        ctx.textBaseline = 'alphabetic';
        for (let k = viewStartK; k <= viewEndK; k++) {
            const px = (k - phase / Math.PI) * PX_PER_PI;
            if (px < -0.5 || px > w + 0.5) continue;   // 越界刻度跳过
            // 刻度短线（下缘 8px）
            ctx.beginPath();
            ctx.moveTo(px + 0.5, h - 14);
            ctx.lineTo(px + 0.5, h - 6);
            ctx.stroke();
            // 刻度标签（靠近右缘时收缩回画布内，保证纸带边缘的刻度标签可见）
            // 标签显示 (k mod 12)π：每 12π 重置为 0（如 12π 处显示 0、13π 处显示 π）
            const label = kLabel(((k % LABEL_MOD) + LABEL_MOD) % LABEL_MOD);
            let lx = px + 3;
            const lw = ctx.measureText(label).width;
            if (lx + lw > w - 2) lx = Math.max(2, w - 2 - lw);
            ctx.fillText(label, lx, h - 4);
        }
        return t;   // 供调用方复用已决议主题（图例色段同步）
    }

    // 图例色段同步（真色同源）：宿主内 .wd-legend .wd-ls[i] 填第 i 轨当前实际线色 ——
    // 色值取自本帧同源解析（多轨调色板 / 单轨覆盖色），调色板与主题变更自动跟随，无静态复制；
    // 图例卡行文由组件层按 Legend 参数渲染（轨序 ↔ 卡行序），本函数仅逐轨填色；卡不存在时零开销
    function fillLegendSwatches(display, t) {
        const host = display.canvas && display.canvas.parentElement;
        if (!host || !display.lastSample) return;
        const swatches = host.querySelectorAll('.wd-legend .wd-ls');
        if (!swatches.length) return;
        const s = display.lastSample;
        const palette = MULTI_COLORS[t];
        const n = Math.min(swatches.length, s.multi ? s.multi.length : 1);
        for (let i = 0; i < n; i++) {
            const color = s.multi ? palette[i % palette.length] : (s.color || WAVE_COLORS[t]);
            swatches[i].style.background = color;
        }
    }

    // 兼容入口：单帧直绘（sample + paint），返回 { maxY }
    function renderFrame(ctx, w, h, data, phase, mOverride, theme) {
        const s = sampleFrame(w, data, phase || 0);
        const M = (mOverride !== undefined && mOverride !== null) ? mOverride : s.maxY;
        paintFrame(ctx, w, h, s, M, theme);
        return { maxY: s.maxY };
    }

    // 按像素密度准备画布：内部分辨率 = CSS 尺寸 × ratio，并设置等比缩放变换。
    // 此后所有绘制均以 CSS 像素为单位，由浏览器矢量光栅化，任意 DPR / 放大下保持锐利。
    // ratio 缺省取 devicePixelRatio（至少 1），调用方可传入更高倍率做超采样。
    function prepareCanvas(canvas, cssWidth, cssHeight, ratio) {
        const r = Math.max(1, ratio || (global.devicePixelRatio || 1));
        canvas.width = Math.round(cssWidth * r);
        canvas.height = Math.round(cssHeight * r);
        canvas.style.width = cssWidth + 'px';
        canvas.style.height = cssHeight + 'px';
        const ctx = canvas.getContext('2d');
        ctx.setTransform(r, 0, 0, r, 0, 0);
        return ctx;
    }

    // ============ 页面级共享时钟调度 ============
    // 语义（v3 终审）：
    //   - 时钟由“页面”创建（createClock），创建即开始计时（相位每秒 +(100/PX_PER_PI)·π），
    //     页面销毁时 disposeClock。
    //   - 同一时钟下可挂任意多个显示器（attachDisplay）：每帧先对所有显示器
    //     eval 局部峰值 → 汇总 M = 全局最大 → 再统一 paint。左移量与 y 尺度
    //     在所有显示器间严格一致。
    //   - 显示器可随时加入/离开：加入即从时钟当前相位续接，不重置。
    //   - t 按帧增量累加（dt 制）；切后台自动停帧，回前台从原相位续走，无跳变。
    const clocks = new Map();      // clockId -> clockState
    const displays = new Map();    // displayId -> { clockId, display }
    let clockSeq = 0;
    let displaySeq = 0;

    // 取画布当前逻辑尺寸（CSS px；未设 style 时回退属性像素）
    function canvasLogicalSize(canvas) {
        const cssW = parseFloat(canvas.style.width);
        const cssH = parseFloat(canvas.style.height);
        return {
            w: Number.isFinite(cssW) ? cssW : canvas.width,
            h: Number.isFinite(cssH) ? cssH : canvas.height
        };
    }

    function startRaf(st) {
        if (!st.active || st.rafId !== null) return;
        st.lastTs = 0;
        st.rafId = global.requestAnimationFrame(function (ts) { tickClock(st, ts); });
    }

    function stopRaf(st) {
        if (st.rafId !== null) {
            global.cancelAnimationFrame(st.rafId);
            st.rafId = null;
        }
    }

    // 帧推进：相位每秒 +(20/PX_PER_PI)·π（波形屏幕左移 20px/s）；随后同步渲染所有显示器
    function tickClock(st, ts) {
        if (!st.active) return;
        if (st.lastTs > 0) {
            let dt = (ts - st.lastTs) / 1000;
            if (dt > 0.25) dt = 0.25;          // 异常长帧钳制（后台暂停由 visibility 处理）
            st.phase += (20 / PX_PER_PI) * Math.PI * dt;        // 相位每秒 +(20/PX_PER_PI)·π（波形左移 20px/s）
        }
        st.lastTs = ts;
        syncClock(st);
        st.rafId = global.requestAnimationFrame(function (nextTs) { tickClock(st, nextTs); });
    }

    // 显示器异常：移除并告警，不拖垮整组时钟
    function dropDisplay(entry, err) {
        if (!entry) return;
        console.error('[waveDisplay] 显示器异常，已自动移除:', entry.display.id, err);
        entry.display.clock.displays.delete(entry.display.id);
        displays.delete(entry.display.id);
    }

    // 帧同步：全部 eval（局部峰值）→ M 汇总 → 全部 paint（统一 y 缩放）
    function syncClock(st) {
        const list = Array.from(st.displays.values());
        let M = 0;
        for (const d of list) {
            try {
                const peak = d.eval(st.phase);
                if (peak > M) M = peak;
            } catch (err) { dropDisplay(displays.get(d.id), err); }
        }
        st.lastM = (M > 0) ? M : FALLBACK_M;
        for (const d of list) {
            if (!st.displays.has(d.id)) continue;   // 已被异常移除
            try { d.paint(st.lastM); }
            catch (err) { dropDisplay(displays.get(d.id), err); }
        }
        if (st.onTick) {
            try { st.onTick(st.phase, st.lastM); } catch (e) { /* 页面回调异常不中断时钟 */ }
        }
    }

    // 创建页面级时钟：创建即开始计时；onTick(phase, M) 每帧回调（供页面刷新读数）
    function createClock(onTick) {
        const id = 'clk' + (++clockSeq);
        const st = {
            id: id, phase: 0, active: true, rafId: null, lastTs: 0,
            pendingResume: false, displays: new Map(), lastM: FALLBACK_M,
            onTick: onTick || null
        };
        clocks.set(id, st);
        startRaf(st);
        return id;
    }

    function pauseClock(clockId) {
        const st = clocks.get(clockId);
        if (!st) return;
        st.active = false;
        stopRaf(st);
    }

    function resumeClock(clockId) {
        const st = clocks.get(clockId);
        if (!st) return;
        st.active = true;
        startRaf(st);
    }

    // 设定相位并立即刷新一帧（暂停态也可用于静态预览）
    function setClockPhase(clockId, phase) {
        const st = clocks.get(clockId);
        if (!st) return;
        st.phase = phase;
        syncClock(st);
    }

    function disposeClock(clockId) {
        const st = clocks.get(clockId);
        if (!st) return;
        st.active = false;
        stopRaf(st);
        st.displays.forEach(function (d) { displays.delete(d.id); });
        st.displays.clear();
        clocks.delete(clockId);
    }

    // 挂载显示器（canvas 需已由 prepareCanvas 就绪；立即按当前相位同步一帧）
    function attachDisplay(clockId, canvas, data, theme) {
        const st = clocks.get(clockId);
        if (!st) throw new Error('[waveDisplay] 时钟不存在: ' + clockId);
        const id = 'disp' + (++displaySeq);
        const display = {
            id: id, clock: st, canvas: canvas,
            data: data || null, theme: theme || 'auto', lastSample: null
        };
        display.eval = function (phase) {
            const sz = canvasLogicalSize(display.canvas);
            display.lastSample = sampleDisplays(sz.w, display.data, phase);
            return display.lastSample.maxY;
        };
        display.paint = function (M) {
            if (!display.lastSample) return;
            const sz = canvasLogicalSize(display.canvas);
            const t = paintFrame(display.canvas.getContext('2d'), sz.w, sz.h,
                display.lastSample, M, display.theme);
            fillLegendSwatches(display, t);   // 图例色段逐帧同步当前轨色
        };
        st.displays.set(id, display);
        displays.set(id, { clockId: clockId, display: display });
        syncClock(st);
        return id;
    }

    // 数据更新（外部重新传入矩阵 → 当前相位不变，立即刷新一帧）
    function updateDisplay(displayId, data) {
        const entry = displays.get(displayId);
        if (!entry) return;
        entry.display.data = data || null;
        syncClock(entry.display.clock);
    }

    function updateDisplayTheme(displayId, theme) {
        const entry = displays.get(displayId);
        if (!entry) return;
        entry.display.theme = theme || 'auto';
        syncClock(entry.display.clock);
    }

    function detachDisplay(displayId) {
        const entry = displays.get(displayId);
        if (!entry) return;
        entry.display.clock.displays.delete(displayId);
        displays.delete(displayId);
        // 时钟仍由页面持有并继续计时，显示器可随时重新加入
    }

    // 查询：供页面刷新读数 / 调试
    function getClockState(clockId) {
        const st = clocks.get(clockId);
        return st ? { phase: st.phase, M: st.lastM } : null;
    }

    function getDisplayPeak(displayId) {
        const entry = displays.get(displayId);
        return entry && entry.display.lastSample ? entry.display.lastSample.maxY : 0;
    }

    // 后台自动停帧、回前台自动续走（所有时钟统一处理，无相位跳变）
    if (global.document) {
        global.document.addEventListener('visibilitychange', function () {
            const hidden = global.document.hidden;
            clocks.forEach(function (st) {
                if (hidden) {
                    if (st.active) { st.pendingResume = true; stopRaf(st); }
                } else if (st.pendingResume) {
                    st.pendingResume = false;
                    startRaf(st);
                }
            });
        });
    }

    // 便捷入口：直接传入已由 prepareCanvas 就绪的 canvas 元素
    // （逻辑尺寸取自 canvas 的 CSS 尺寸，缺省回退到属性像素尺寸）
    function renderFrameCanvas(canvas, data, phase, mOverride, theme) {
        const sz = canvasLogicalSize(canvas);
        return renderFrame(canvas.getContext('2d'), sz.w, sz.h, data, phase || 0, mOverride, theme);
    }

    global.waveDisplay = {
        PX_PER_PI: PX_PER_PI,
        sampleFrame: sampleFrame,
        paintFrame: paintFrame,
        renderFrame: renderFrame,
        prepareCanvas: prepareCanvas,
        renderFrameCanvas: renderFrameCanvas,
        resolveTheme: resolveTheme,
        createClock: createClock,
        pauseClock: pauseClock,
        resumeClock: resumeClock,
        setClockPhase: setClockPhase,
        disposeClock: disposeClock,
        attachDisplay: attachDisplay,
        updateDisplay: updateDisplay,
        updateDisplayTheme: updateDisplayTheme,
        detachDisplay: detachDisplay,
        getClockState: getClockState,
        getDisplayPeak: getDisplayPeak
    };
})(window);
