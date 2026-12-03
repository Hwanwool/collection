// waveHost.js —— Blazor 组件与 waveDisplay 内核之间的页面胶水（非模块，全局 script）。
//
// 职责：把 <WaveDisplay> 组件渲染的 <canvas> 接入页面级共享时钟 ——
//   测量宿主内容宽度（视口宽自适应，无固定上限）、按 DPR 超采样（≥2）准备画布、
//   随容器尺寸 / 显示器缩放变化自动重布局，并把组件的矩阵数据（{a,b,f}）与
//   主题 / 波形色转发给 waveDisplay 内核 API。
// 所有绘制与调度语义都在全局 waveDisplay（wwwroot/js/waveDisplay.js）。
// 本文件仅暴露四个 interop 入口：waveHost.attach / setSeries / setTheme / detach。
(function (global) {
    'use strict';

    const entries = new Map();      // 内核 displayId -> { canvas, host, kernelId, data }
    const hostId = new WeakMap();   // host 元素 -> displayId（ResizeObserver 回调反查）

    // 规整 .NET 传入的数据：单条 {a,b,f}（color 可选覆盖波形色）；
    // 多轨 { tracks: { 键: {a,b,f} } }（键值对象，非数组；各轨列数可不同）原样规整透传，
    // 颜色由内核调色板按轨序轮换（忽略 color 覆盖）
    function buildData(series, color) {
        if (series && series.tracks && typeof series.tracks === 'object') {
            const tracks = {};
            const keys = Object.keys(series.tracks);
            for (let i = 0; i < keys.length; i++) {
                const t = series.tracks[keys[i]] || {};
                tracks[keys[i]] = {
                    a: Array.isArray(t.a) ? t.a : [],
                    b: Array.isArray(t.b) ? t.b : [],
                    f: Array.isArray(t.f) ? t.f : []
                };
            }
            return { tracks: tracks };
        }
        const s = series || {};
        const data = {
            a: Array.isArray(s.a) ? s.a : [],
            b: Array.isArray(s.b) ? s.b : [],
            f: Array.isArray(s.f) ? s.f : []
        };
        if (color) data.color = color;
        return data;
    }

    // 重布局：画布宽 = 宿主内容宽（下限 200px），高 100px，DPR 超采样 ≥2；
    // 布局后以同一数据强制同步一帧，避免 buffer 重置造成的空白闪烁
    function relayout(entry) {
        const cssW = Math.max(200, Math.floor(entry.host.clientWidth));
        const ratio = Math.max(2, global.devicePixelRatio || 1);
        global.waveDisplay.prepareCanvas(entry.canvas, cssW, 100, ratio);
        global.waveDisplay.updateDisplay(entry.kernelId, entry.data);
    }

    const resizeObserver = new ResizeObserver(function (list) {
        for (const item of list) {
            const kernelId = hostId.get(item.target);
            if (kernelId) relayout(entries.get(kernelId));
        }
    });

    // —— 挂接：WaveDisplay 首帧渲染后调用；返回内核显示器 id ——
    // clockId：WaveClock 的内核时钟 id；canvas：组件渲染的画布元素；
    // series：{ a, b, f }（null 视为空数据）；theme：'auto'/'light'/'dark'；color：波形色覆盖（可选）
    function attach(clockId, canvas, series, theme, color) {
        const host = canvas.parentElement;
        if (!host) throw new Error('[waveHost] canvas 缺少宿主容器');
        const data = buildData(series, color);
        const kernelId = global.waveDisplay.attachDisplay(clockId, canvas, data, theme || 'auto');
        const entry = { canvas: canvas, host: host, kernelId: kernelId, data: data };
        entries.set(kernelId, entry);
        hostId.set(host, kernelId);
        relayout(entry);
        resizeObserver.observe(host);
        return kernelId;
    }

    // —— 外部更新（组件参数变化）：重推矩阵数据 / 波形色，相位连续、立即刷新一帧 ——
    function setSeries(kernelId, series, color) {
        const entry = entries.get(kernelId);
        if (!entry) return;
        entry.data = buildData(series, color);
        global.waveDisplay.updateDisplay(kernelId, entry.data);
    }

    function setTheme(kernelId, theme) {
        const entry = entries.get(kernelId);
        if (!entry) return;
        global.waveDisplay.updateDisplayTheme(kernelId, theme || 'auto');
    }

    // —— 摘除：组件销毁时调用；时钟继续计时，其余显示器不受影响 ——
    function detach(kernelId) {
        const entry = entries.get(kernelId);
        if (!entry) return;
        resizeObserver.unobserve(entry.host);
        hostId.delete(entry.host);
        entries.delete(kernelId);
        global.waveDisplay.detachDisplay(kernelId);
    }

    // 显示器缩放（DPI）变化：重建匹配监听并全部重布局（等比矢量绘制任意 DPR 锐利）
    let dprQuery = null;
    function watchDprChange() {
        if (dprQuery) {
            try { dprQuery.removeEventListener('change', onDprChange); } catch (e) { /* 老式浏览器无 removeEventListener */ }
        }
        dprQuery = global.matchMedia('(resolution: ' + (global.devicePixelRatio || 1) + 'dppx)');
        dprQuery.addEventListener('change', onDprChange);
    }
    function onDprChange() {
        watchDprChange();
        entries.forEach(relayout);
    }
    if (global.matchMedia) watchDprChange();

    global.waveHost = {
        attach: attach,
        setSeries: setSeries,
        setTheme: setTheme,
        detach: detach
    };
})(window);
