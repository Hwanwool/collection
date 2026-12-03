// Home 页 f/A/B 文本列宽度同步：每组（一个 .param = f/A/B 三个排序区）取全部参数行
// （.pv-line，含比较模式追加的撇号组行）中最长文本行的自然宽度作为该组宽度（“最大的最小值”）；
// 文本变动后由组件每次渲染回调同步。
// 另：.pv-zone 三区滚动位置联动（区内容超高时，滚任一区其余两区同步）也注册于此。
(function () {
    // 文本测宽探针：与行文本同字体、不换行、脱离布局
    var probe = null;

    function textWidth(text, font) {
        if (!probe) {
            probe = document.createElement('span');
            probe.style.cssText = 'position:fixed;left:-9999px;top:0;visibility:hidden;white-space:nowrap;';
            document.body.appendChild(probe);
        }
        probe.style.font = font;
        probe.textContent = text;
        return probe.getBoundingClientRect().width;
    }

    // 同步指定范围内每个 .param 的宽度（scope 为空 = 全文档）
    window.homeTextSync = function (scope) {
        var params = (scope || document).querySelectorAll('.param');
        params.forEach(function (p) {
            var lines = p.querySelectorAll('.pv-zone .pv-line');
            if (!lines.length) return;
            var cs = getComputedStyle(lines[0]);
            var pad = parseFloat(getComputedStyle(p).paddingLeft || 0) +
                      parseFloat(getComputedStyle(p).paddingRight || 0);
            var max = 0;
            lines.forEach(function (s) {
                var w = textWidth(s.textContent || '', cs.font);
                if (w > max) max = w;
            });
            p.style.width = (max + pad) + 'px';
        });
    };

    // 三区滚动联动：同一 .param 内任一 .pv-zone 滚动时，其余两区同步到相同 scrollTop。
    // scroll 不冒泡 → 用捕获阶段监听 document；程序写入 scrollTop 不派发 scroll 事件 → 无回环。
    document.addEventListener('scroll', function (e) {
        var zone = e.target;
        if (!zone || !zone.classList || !zone.classList.contains('pv-zone')) return;
        var zones = zone.parentElement.querySelectorAll('.pv-zone');
        zones.forEach(function (z) {
            if (z !== zone) z.scrollTop = zone.scrollTop;
        });
    }, true);
})();
