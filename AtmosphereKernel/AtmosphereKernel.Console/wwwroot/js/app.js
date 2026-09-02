/**
 * AtmosphereKernel Web —— 3D 场景基础（单元 2）
 * 正交相机 + 网格地面 + 拖拽旋转/平移 + 滚轮缩放（焦点 = 鼠标射线与最早交会图层的交点）
 *
 * 坐标约定（内核矩阵 [y][x] → 世界坐标）：
 *   格 (x, y) 中心 = 世界 (x + 0.5, 0, y + 0.5)，地图范围 X:[0,W] Z:[0,H]，Y 向上为层叠方向。
 *   热力层（单元 3）/ 实体柱体（单元 4）按此约定置于地面之上。
 */
(function () {
    'use strict';

    // ==================== 常量 ====================
    const VIEW_SIZE = 40;            // zoom=1 时可见高度（地图 30 + 边距）
    const MIN_ZOOM = 0.25;
    const MAX_ZOOM = 40;
    const HOME_POS = new THREE.Vector3(38, 32, 38);   // 初始相机位置（斜俯视角）
    const HOME_TARGET = new THREE.Vector3(15, 0, 15); // 初始注视点（地图中心）

    // 地图尺寸（随快照/关卡变化；地面/格线/边界框/热力层/元素层几何均按此构建）
    let mapW = 30, mapH = 30;

    // 热力层：每维度一层平面，真实 z 堆叠，全部位于基准面（地面网格 y=0）下方：
    // 第 i 层高 = HEAT_BASE + i * HEAT_STEP（HEAT_STEP 为负 → 逐层下沉），层 0 最浅、层 5 最深
    const HEAT_BASE = -0.4;
    const HEAT_STEP = -0.8;
    const GRID_LIFT = 0.02;  // 网格线悬浮高度：始终绘制在对应热力面上方 0.02

    // 实体层（单元 4）：基准面用于地图层（移动轨迹线/顾客/产生器），柱体底部 = 基准面 y=0
    const ENTITY_BASE_Y = 0;
    const CUSTOMER_R = 0.28;   // 顾客柱半径（外接圆）
    const CUSTOMER_H = 0.5;    // 顾客柱高
    const GEN_R = 0.35;        // 产生器五角星外径
    const GEN_H = 0.75;        // 产生器柱高（略高于顾客柱）

    // ==================== 场景 ====================
    const scene = new THREE.Scene();
    scene.background = new THREE.Color(0x0f1117);

    // 环境光 + 方向光：实体柱体（MeshLambertMaterial）依靠方向光产生明暗立体感
    scene.add(new THREE.AmbientLight(0xffffff, 0.7));
    const dirLight = new THREE.DirectionalLight(0xffffff, 1.2);
    dirLight.position.set(25, 40, 15);
    scene.add(dirLight);

    // ==================== 相机（正交） ====================
    const camera = new THREE.OrthographicCamera(-1, 1, 1, -1, -500, 500);
    camera.zoom = 1;
    camera.position.copy(HOME_POS);
    camera.lookAt(HOME_TARGET);

    // ==================== 渲染器 ====================
    const renderer = new THREE.WebGLRenderer({ antialias: true });
    renderer.setPixelRatio(Math.min(window.devicePixelRatio, 2));
    document.getElementById('scene').appendChild(renderer.domElement);

    // ==================== 基准面（仅格线，无填充色） ====================
    // 基准面 = 地面网格 y=0：地图层（轨迹线/顾客/产生器）所在平面，地下热力层从任意角度透出。
    // 保留一个透明焦点平面（opacity 0 不可见但可射线命中）：滚轮缩放焦点在格线空隙处仍可命中回退。
    const ground = new THREE.Mesh(
        new THREE.PlaneGeometry(mapW, mapH),
        new THREE.MeshBasicMaterial({ transparent: true, opacity: 0, depthWrite: false, side: THREE.DoubleSide })
    );
    ground.rotation.x = -Math.PI / 2;
    ground.position.set(mapW / 2, 0, mapH / 2);
    ground.name = 'ground';
    scene.add(ground);

    // 基准面格线（无填充背景衬托，提亮保证可见）
    let grid = new THREE.GridHelper(mapW, mapH, 0x5d6a8c, 0x3f4760);
    grid.position.set(mapW / 2, 0.01, mapH / 2);
    scene.add(grid);

    // 地图边界框线
    let border = new THREE.LineSegments(
        new THREE.EdgesGeometry(new THREE.BoxGeometry(mapW, 0.02, mapH)),
        new THREE.LineBasicMaterial({ color: 0x89b4fa, transparent: true, opacity: 0.55 })
    );
    border.position.set(mapW / 2, 0.02, mapH / 2);
    scene.add(border);

    // ==================== 可聚焦图层（滚轮缩放焦点候选） ====================
    // 地面 + 全部热力层；Raycaster 自动跳过 visible=false 的层（即"最早交会可见图层"）
    const focusables = [ground];

    // ==================== 热力层（每维度一层平面几何体，顶点色 RGBA） ====================
    // 颜色：HSL 蓝(240°)→红(0°) 渐变；alpha 带下限（低值格不再完全透明，避免归一化后多数格隐形）
    function heatColor(t) {
        const col = new THREE.Color();
        col.setHSL((1 - t) * 2 / 3, 0.85, 0.45 + 0.2 * t);
        return { r: col.r, g: col.g, b: col.b, a: t <= 0.001 ? 0 : 0.15 + 0.75 * t };
    }

    // 单层网格：mapW×mapH 格 × 4 顶点不共享（相邻格独立着色，格内均匀），每格 2 三角形
    function buildHeatLayerMesh() {
        const positions = new Float32Array(mapW * mapH * 4 * 3);
        const colors = new Float32Array(mapW * mapH * 4 * 4);
        const indices = [];
        let vi = 0;
        for (let y = 0; y < mapH; y++) {
            for (let x = 0; x < mapW; x++) {
                const corners = [[x, y], [x + 1, y], [x, y + 1], [x + 1, y + 1]];
                for (let k = 0; k < 4; k++) {
                    positions[vi * 3] = corners[k][0];
                    positions[vi * 3 + 1] = 0;
                    positions[vi * 3 + 2] = corners[k][1];
                    vi++;
                }
                indices.push(vi - 4, vi - 3, vi - 2, vi - 3, vi - 1, vi - 2);
            }
        }
        const geo = new THREE.BufferGeometry();
        geo.setAttribute('position', new THREE.BufferAttribute(positions, 3));
        geo.setAttribute('color', new THREE.BufferAttribute(colors, 4));
        geo.setIndex(indices);
        const mat = new THREE.MeshBasicMaterial({
            vertexColors: true,
            transparent: true,
            depthWrite: false,
            side: THREE.DoubleSide
        });
        return new THREE.Mesh(geo, mat);
    }

    // 自绘网格线：(mapH+1) 条横向 + (mapW+1) 条纵向，每条 2 顶点（不依赖 GridHelper 内部结构，渲染行为完全可控）
    function buildGridLines() {
        const verts = [];
        for (let i = 0; i <= mapH; i++) {
            verts.push(0, 0, i, mapW, 0, i);   // x 方向线（z = i）
        }
        for (let i = 0; i <= mapW; i++) {
            verts.push(i, 0, 0, i, 0, mapH);   // z 方向线（x = i）
        }
        const geo = new THREE.BufferGeometry();
        geo.setAttribute('position', new THREE.Float32BufferAttribute(verts, 3));
        const mat = new THREE.LineBasicMaterial({
            color: 0x9aa9d4,
            transparent: true,
            opacity: 0.45,      // 半透明：热力色可透出，线条柔和
            depthWrite: false   // 不写深度：热力面不被其遮挡
        });
        return new THREE.LineSegments(geo, mat);
    }

    // 按维度矩阵重算整层顶点色（矩阵 [y][x]，行 = z，列 = x），返回层最大值（按钮标注用）
    // 对数拉伸 + 固定基准 floor：绝对值涨跌直接反映到颜色，低值格也可见（不再被本帧 max 归一化抹平）
    function paintHeatLayer(mesh, matrix, floor) {
        const colors = mesh.geometry.attributes.color.array;
        let max = 0;
        for (let y = 0; y < mapH; y++) {
            for (let x = 0; x < mapW; x++) {
                const v = matrix[y][x];
                if (v > max) { max = v; }
            }
        }
        const denom = floor > 0 ? Math.log(1 + floor) : 1;
        let ci = 0;
        for (let y = 0; y < mapH; y++) {
            for (let x = 0; x < mapW; x++) {
                const v = matrix[y][x];
                const t = v > 0 ? Math.min(1, Math.log(1 + v) / denom) : 0;
                const c = heatColor(t);
                for (let k = 0; k < 4; k++) {
                    colors[ci] = c.r;
                    colors[ci + 1] = c.g;
                    colors[ci + 2] = c.b;
                    colors[ci + 3] = c.a;
                    ci += 4;
                }
            }
        }
        mesh.geometry.attributes.color.needsUpdate = true;
        return max;
    }

    // 固定基准（每层每数据源启动时定一次，不随帧变）：感知上限 = 首帧峰值 × 2，下限 50 保证低量级也展开
    function heatFloor(matrix) {
        let max = 0;
        for (let y = 0; y < mapH; y++) {
            for (let x = 0; x < mapW; x++) {
                const v = matrix[y][x];
                if (v > max) { max = v; }
            }
        }
        return Math.max(50, max * 2);
    }

    // ==================== 控制（拖拽旋转/平移；滚轮缩放自实现） ====================
    const controls = new THREE.OrbitControls(camera, renderer.domElement);
    controls.enableDamping = true;
    controls.dampingFactor = 0.08;
    controls.enableZoom = false;          // 原生缩放关闭，滚轮由 zoom-to-cursor 接管
    controls.target.copy(HOME_TARGET);
    // 键位：中键按住拖动旋转（滚轮缩放不变）；左键不绑定（仅用于拾取/放置）；右键平移
    controls.mouseButtons = {
        LEFT: null,
        MIDDLE: THREE.MOUSE.ROTATE,
        RIGHT: THREE.MOUSE.PAN
    };
    controls.update();

    // ==================== 滚轮缩放：焦点 = 鼠标射线最近命中 ====================
    const raycaster = new THREE.Raycaster();
    const pointer = new THREE.Vector2();
    let focusPoint = null;                // 最近交会点（世界坐标），无命中时退化为注视点

    renderer.domElement.addEventListener('wheel', onWheel, { passive: false });

    function updatePointer(e) {
        const rect = renderer.domElement.getBoundingClientRect();
        pointer.x = ((e.clientX - rect.left) / rect.width) * 2 - 1;
        pointer.y = -((e.clientY - rect.top) / rect.height) * 2 + 1;
    }

    function onWheel(e) {
        e.preventDefault();
        updatePointer(e);
        raycaster.setFromCamera(pointer, camera);
        const hits = raycaster.intersectObjects(focusables, false);
        focusPoint = hits.length > 0 ? hits[0].point.clone() : null;

        // 滚轮向上放大（deltaY<0），指数平滑步长
        const factor = Math.pow(0.95, e.deltaY / 40);
        const newZoom = THREE.MathUtils.clamp(camera.zoom * factor, MIN_ZOOM, MAX_ZOOM);
        const ratio = newZoom / camera.zoom;
        if (Math.abs(ratio - 1) < 1e-6) { return; }
        camera.zoom = newZoom;
        camera.updateProjectionMatrix();
        if (focusPoint) {
            // 正交相机保持焦点屏幕位置不变：C' = P + (C - P) / ratio，target 同比例变换
            camera.position.sub(focusPoint).divideScalar(ratio).add(focusPoint);
            controls.target.sub(focusPoint).divideScalar(ratio).add(focusPoint);
        }
        controls.update();
    }

    // ==================== 视图适配（窗口尺寸 / 重置视角） ====================
    function onResize() {
        const w = window.innerWidth;
        const h = window.innerHeight;
        const aspect = w / h;
        camera.left = -VIEW_SIZE * aspect / 2;
        camera.right = VIEW_SIZE * aspect / 2;
        camera.top = VIEW_SIZE / 2;
        camera.bottom = -VIEW_SIZE / 2;
        camera.updateProjectionMatrix();
        renderer.setSize(w, h);
    }

    function resetView() {
        camera.zoom = 1;
        camera.position.copy(HOME_POS);
        controls.target.copy(HOME_TARGET);
        camera.lookAt(HOME_TARGET);
        camera.updateProjectionMatrix();
        controls.update();
    }

    window.addEventListener('resize', onResize);
    document.getElementById('btn-reset-view').addEventListener('click', resetView);

    // ==================== 状态栏 + 热力层数据（/api/state） ====================
    const statusEl = document.getElementById('status');
    const heatBox = document.getElementById('heat-buttons');

    // 热力层实例：{ dim, conv, raw, mesh, btn, maxConv, maxRaw }
    const heatLayers = [];
    let heatSource = 'Conv';   // 数据源：Conv 卷积图 / Raw 原始图

    function buildStatusBar(s) {
        statusEl.textContent = '';
        var lines = [
            ['ok', '● 已连接'],
            ['', '地图 ' + s.Width + '×' + s.Height],
            ['', '维度 ' + s.Dimensions.length + '：' + s.Dimensions.join(' / ')],
            ['', '顾客 ' + s.Customers.length + ' · 产生器 ' + s.Generators.length],
            ['hint', '拖拽旋转 · 滚轮缩放 · 右键平移']
        ];
        for (var i = 0; i < lines.length; i++) {
            var span = document.createElement('span');
            if (lines[i][0] === 'ok') { span.className = 'ok'; }
            else if (lines[i][0] === 'hint') { span.style.color = '#585b70'; }
            span.textContent = lines[i][1];
            statusEl.appendChild(span);
            if (i < lines.length - 1) { statusEl.appendChild(document.createElement('br')); }
        }
    }

    // 画面顶部收益徽章：关卡收益字典分键展示（键名 turnover 显示为“营业额”；空字典显示“收益 0”），随快照刷新
    function updateTurnoverBadge(s) {
        const e = s.Earnings || {};
        const keys = Object.keys(e);
        if (keys.length === 0) { document.getElementById('turnover-badge').textContent = '收益 0'; return; }
        document.getElementById('turnover-badge').textContent = keys.map(function (k) {
            return (k === 'turnover' ? '营业额' : k) + ' ' + e[k];
        }).join(' · ');
    }

    // 层按钮文本：●/○ 显隐状态 + 维度名 + 当前数据源层最大值
    function refreshHeatBtn(layer) {
        const max = heatSource === 'Conv' ? layer.maxConv : layer.maxRaw;
        const dot = layer.mesh.visible ? '●' : '○';
        layer.btn.textContent = dot + ' ' + layer.dim + (max > 0 ? ' ' + Math.round(max) : '');
    }

    function repaintHeatLayer(layer) {
        if (heatSource === 'Conv') {
            if (layer.convFloor == null) { layer.convFloor = heatFloor(layer.conv); }
            layer.maxConv = paintHeatLayer(layer.mesh, layer.conv, layer.convFloor);
        } else {
            if (layer.rawFloor == null) { layer.rawFloor = heatFloor(layer.raw); }
            layer.maxRaw = paintHeatLayer(layer.mesh, layer.raw, layer.rawFloor);
        }
        refreshHeatBtn(layer);
    }

    function setHeatVisible(visible) {
        for (var i = 0; i < heatLayers.length; i++) {
            heatLayers[i].mesh.visible = visible;
            heatLayers[i].grid.visible = visible;
            heatLayers[i].btn.classList.toggle('on', visible);
            refreshHeatBtn(heatLayers[i]);
        }
    }

    // 按快照构建热力层（每维度一层，高度 = HEAT_BASE + i * HEAT_STEP，i 为维度顺序）
    function buildHeatUI(s) {
        heatBox.textContent = '';
        // 数据源切换：卷积图（平滑氛围）/ 原始图（格值直显）
        const srcBtn = document.createElement('button');
        srcBtn.className = 'btn';
        srcBtn.textContent = '数据源：卷积图';
        srcBtn.addEventListener('click', function () {
            heatSource = heatSource === 'Conv' ? 'Raw' : 'Conv';
            srcBtn.textContent = '数据源：' + (heatSource === 'Conv' ? '卷积图' : '原始图');
            for (var i = 0; i < heatLayers.length; i++) { repaintHeatLayer(heatLayers[i]); }
        });
        heatBox.appendChild(srcBtn);
        // 全部显示 / 全部隐藏
        const allBtn = document.createElement('button');
        allBtn.className = 'btn';
        allBtn.textContent = '全部显示';
        allBtn.addEventListener('click', function () { setHeatVisible(true); });
        heatBox.appendChild(allBtn);
        const noneBtn = document.createElement('button');
        noneBtn.className = 'btn';
        noneBtn.textContent = '全部隐藏';
        noneBtn.addEventListener('click', function () { setHeatVisible(false); });
        heatBox.appendChild(noneBtn);
        // 元素层显隐（基准面下第一层：地格元素文字）
        const elemBtn = document.createElement('button');
        elemBtn.className = 'btn' + (elemVisible ? ' on' : '');
        elemBtn.textContent = (elemVisible ? '●' : '○') + ' 元素';
        elemBtn.addEventListener('click', function () {
            elemVisible = !elemVisible;
            elemMesh.visible = elemVisible;
            elemBtn.classList.toggle('on');
            elemBtn.textContent = (elemVisible ? '●' : '○') + ' 元素';
        });
        heatBox.appendChild(elemBtn);
        // 每维度一层 + 显隐按钮
        for (var i = 0; i < s.Dimensions.length; i++) {
            const dim = s.Dimensions[i];
            const layer = {
                dim: dim,
                conv: s.Conv[dim],
                raw: s.Raw[dim],
                mesh: buildHeatLayerMesh()
            };
            layer.mesh.position.y = HEAT_BASE + i * HEAT_STEP;
            // 层序反转后按深度从深到浅交替排序：层 i 热力面 = 2*(N-1-i)，网格线 = +1（紧随本层热力面之后）
            layer.mesh.renderOrder = 2 * (s.Dimensions.length - 1 - i);
            layer.mesh.name = 'heat-' + dim;
            scene.add(layer.mesh);
            focusables.push(layer.mesh);
            const hgrid = buildGridLines();
            hgrid.position.set(0, layer.mesh.position.y + GRID_LIFT, 0);
            hgrid.renderOrder = layer.mesh.renderOrder + 1;
            hgrid.name = 'heat-grid-' + dim;
            scene.add(hgrid);
            layer.grid = hgrid;
            const btn = document.createElement('button');
            btn.className = 'btn on';
            btn.addEventListener('click', function (l) {
                return function () {
                    l.mesh.visible = !l.mesh.visible;
                    l.grid.visible = l.mesh.visible;
                    l.btn.classList.toggle('on');
                    refreshHeatBtn(l);
                };
            }(layer));
            layer.btn = btn;
            heatBox.appendChild(btn);
            heatLayers.push(layer);
            repaintHeatLayer(layer);
        }
    }

    // ==================== 元素层（单元 7）：地格元素文字（基准面下第一层） ====================
    // 整层一张 CanvasTexture：每格 96px，元素名: 数量 纵向排布，字号自适应保证全部文字在格内
    const ELEM_LAYER_Y = -0.2;        // 基准面(0) 与热力层第一层(-0.4) 之间
    const ELEM_CELL = 96;             // 每格画布像素
    const elemCanvas = document.createElement('canvas');
    elemCanvas.width = mapW * ELEM_CELL;
    elemCanvas.height = mapH * ELEM_CELL;
    const elemCtx = elemCanvas.getContext('2d');
    let elemTexture = null;
    let elemMesh = null;
    let elemVisible = true;           // 显隐按钮状态（buildHeatUI 重建时同步）
    let elemCacheJson = '';           // 元素数据指纹：未变化不重绘

    function buildElementLayer() {
        elemTexture = new THREE.CanvasTexture(elemCanvas);
        elemTexture.minFilter = THREE.LinearFilter;
        elemTexture.generateMipmaps = false;
        elemMesh = new THREE.Mesh(
            new THREE.PlaneGeometry(mapW, mapH),
            new THREE.MeshBasicMaterial({ map: elemTexture, transparent: true, depthWrite: false, side: THREE.DoubleSide })
        );
        elemMesh.rotation.x = -Math.PI / 2;
        elemMesh.position.set(mapW / 2, ELEM_LAYER_Y, mapH / 2);
        elemMesh.renderOrder = 999;   // 最后绘制：在所有热力层之上（深度测试仍保证实体柱遮挡）
        elemMesh.name = 'elem-layer';
        scene.add(elemMesh);
    }

    // 地图尺寸变化：重建地面几何/格线/边界框/元素层画布（热力层由调用方销毁后重建）
    function rebuildMapBase() {
        ground.geometry.dispose();
        ground.geometry = new THREE.PlaneGeometry(mapW, mapH);
        ground.position.set(mapW / 2, 0, mapH / 2);
        scene.remove(grid);
        grid = new THREE.GridHelper(mapW, mapH, 0x5d6a8c, 0x3f4760);
        grid.position.set(mapW / 2, 0.01, mapH / 2);
        scene.add(grid);
        scene.remove(border);
        border = new THREE.LineSegments(
            new THREE.EdgesGeometry(new THREE.BoxGeometry(mapW, 0.02, mapH)),
            new THREE.LineBasicMaterial({ color: 0x89b4fa, transparent: true, opacity: 0.55 })
        );
        border.position.set(mapW / 2, 0.02, mapH / 2);
        scene.add(border);
        if (elemMesh) {
            scene.remove(elemMesh);
            elemMesh.geometry.dispose();
            elemMesh.material.dispose();
            elemMesh = null;
        }
        elemCanvas.width = mapW * ELEM_CELL;
        elemCanvas.height = mapH * ELEM_CELL;
        elemCacheJson = '';   // 强制元素层整层重绘（新画布全空）
        buildElementLayer();
    }

    // 销毁全部热力层（几何/网格线/按钮/焦点候选），维度或尺寸变化时重建
    function destroyHeatLayers() {
        for (let i = 0; i < heatLayers.length; i++) {
            const l = heatLayers[i];
            scene.remove(l.mesh);
            scene.remove(l.grid);
            l.mesh.geometry.dispose();
            l.grid.geometry.dispose();
            const fi = focusables.indexOf(l.mesh);
            if (fi >= 0) { focusables.splice(fi, 1); }
        }
        heatLayers.length = 0;
    }

    // 重绘整层文字：每格“元素名: 数量”纵向排布，字号自适应缩放至全部文字在格内
    function paintElementLayer(elements) {
        const ctx = elemCtx;
        ctx.clearRect(0, 0, elemCanvas.width, elemCanvas.height);
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        for (const key in elements) {
            const comma = key.indexOf(',');
            const x = parseInt(key.slice(0, comma), 10);
            const y = parseInt(key.slice(comma + 1), 10);
            const items = [];
            for (const name in elements[key]) { items.push(name + ': ' + elements[key][name]); }
            // 字号自适应：最长行宽 ≤ 0.94 格宽，总高（行数 × 字号 × 1.3）≤ 0.94 格高
            let size = 22;
            const maxW = ELEM_CELL * 0.94, maxH = ELEM_CELL * 0.94;
            for (;;) {
                ctx.font = 'bold ' + size + 'px "Microsoft YaHei", sans-serif';
                let w = 0;
                for (let i = 0; i < items.length; i++) { w = Math.max(w, ctx.measureText(items[i]).width); }
                if ((w <= maxW && items.length * size * 1.3 <= maxH) || size <= 6) { break; }
                size = Math.max(6, Math.floor(size * 0.78));
            }
            ctx.font = 'bold ' + size + 'px "Microsoft YaHei", sans-serif';
            ctx.lineWidth = Math.max(2, size / 8);
            ctx.strokeStyle = 'rgba(8, 10, 20, 0.95)';   // 深色描边保证任意热力底色上可读
            ctx.fillStyle = '#eef1fa';
            const cx = (x + 0.5) * ELEM_CELL;
            const startY = (y + 0.5) * ELEM_CELL - (items.length - 1) * size * 0.65;
            for (let i = 0; i < items.length; i++) {
                const ty = startY + i * size * 1.3;
                ctx.strokeText(items[i], cx, ty);
                ctx.fillText(items[i], cx, ty);
            }
        }
        if (elemTexture) { elemTexture.needsUpdate = true; }
    }

    // 元素数据变化才重绘（指纹比较）：顾客移动不写地格元素，避免每帧全量文字重绘
    function updateElementLayer(s) {
        const json = JSON.stringify(s.Elements || {});
        if (json === elemCacheJson) { return; }
        elemCacheJson = json;
        paintElementLayer(s.Elements || {});
    }

    buildElementLayer();

    // ==================== 实体层（单元 4）：顾客/产生器柱体 + 贴地轨迹线 + 点击详情 ====================
    // 标识符形状：⬤ 圆柱 / ○ 空心圆柱 / ◆◇ 菱形柱 / ▲△ 三角柱（按内核 MarkerChar 映射）
    // 15 色：ConsoleColor 1-15（VGA 调色板），深色在暗背景下提亮 35% 保证可见
    const CONSOLE_COLORS = [
        null,
        0x000080, 0x008000, 0x008080, 0x800000, 0x800080, 0x808000, 0xc0c0c0, 0x808080,
        0x0000ff, 0x00ff00, 0x00ffff, 0xff0000, 0xff00ff, 0xffff00, 0xffffff
    ];
    const COLOR_NAMES = { 1: '深蓝', 2: '深绿', 3: '深青', 4: '深红', 5: '深紫', 6: '橄榄', 7: '灰', 8: '深灰', 9: '蓝', 10: '绿', 11: '青', 12: '红', 13: '紫', 14: '黄', 15: '白' };
    const SHAPE_NAMES = { 11044: '圆柱', 9675: '空心圆柱', 9670: '菱形柱', 9671: '菱形柱', 9650: '三角柱', 9651: '三角柱' };

    // 深色提亮：向白色混合 t，保持色相不失真
    function brightenColor(hex, t) {
        const c = new THREE.Color(hex);
        return new THREE.Color(c.r + (1 - c.r) * t, c.g + (1 - c.g) * t, c.b + (1 - c.b) * t);
    }

    // 顾客柱几何：按标识符字符映射形状
    function buildCustomerGeometry(ch) {
        switch (ch) {
            case 11044: // ⬤ 实心圆柱
                return new THREE.CylinderGeometry(CUSTOMER_R, CUSTOMER_R, CUSTOMER_H, 24);
            case 9675: { // ○ 空心圆柱：管壁（外壁 0.28 / 内壁 0.18，与实心圆柱同高）
                const pts = [
                    new THREE.Vector2(0.18, 0), new THREE.Vector2(CUSTOMER_R, 0),
                    new THREE.Vector2(CUSTOMER_R, CUSTOMER_H), new THREE.Vector2(0.18, CUSTOMER_H)
                ];
                return new THREE.LatheGeometry(pts, 24);
            }
            case 9670: case 9671: { // ◆/◇ 菱形柱：方柱绕 Y 旋转 45°（截面为菱形）
                const g = new THREE.CylinderGeometry(0.3, 0.3, CUSTOMER_H, 4);
                g.rotateY(Math.PI / 4);
                return g;
            }
            case 9650: case 9651: // ▲/△ 三角柱
                return new THREE.CylinderGeometry(0.3, 0.3, CUSTOMER_H, 3);
            default:
                return new THREE.CylinderGeometry(CUSTOMER_R, CUSTOMER_R, CUSTOMER_H, 24);
        }
    }

    // 产生器柱：五角星拉伸柱体（Extrude 沿 Z 拉伸后绕 X 转 -90° 使高度朝 Y）
    function buildStarGeometry() {
        const R = GEN_R, r = R * 0.382;
        const shape = new THREE.Shape();
        for (let i = 0; i < 10; i++) {
            const rad = i % 2 === 0 ? R : r;
            const a = (i * 36 - 90) * Math.PI / 180;
            const x = Math.cos(a) * rad, y = Math.sin(a) * rad;
            if (i === 0) { shape.moveTo(x, y); } else { shape.lineTo(x, y); }
        }
        shape.closePath();
        const geo = new THREE.ExtrudeGeometry(shape, { depth: GEN_H, bevelEnabled: false });
        geo.rotateX(-Math.PI / 2);
        return geo;
    }

    // 实体层：顾客柱（形状×颜色）+ 产生器柱（黄色五角星），柱底 = ENTITY_BASE_Y
    const entityMeshes = [];              // 拾取目标列表
    const entityInfo = new Map();         // mesh → { kind, data }

    function removeEntityMesh(mesh) {
        scene.remove(mesh);
        mesh.geometry.dispose();
        mesh.material.dispose();
        const i = entityMeshes.indexOf(mesh);
        if (i >= 0) { entityMeshes.splice(i, 1); }
        entityInfo.delete(mesh);
    }

    function addCustomerMesh(c) {
        const mesh = new THREE.Mesh(
            buildCustomerGeometry(c.MarkerChar),
            new THREE.MeshLambertMaterial({ color: brightenColor(CONSOLE_COLORS[c.MarkerColor] || 0xffffff, 0.35) })
        );
        mesh.position.set(c.X + 0.5, ENTITY_BASE_Y + CUSTOMER_H / 2, c.Y + 0.5);
        mesh.name = 'cust-' + c.Id;
        scene.add(mesh);
        entityMeshes.push(mesh);
        entityInfo.set(mesh, { kind: 'customer', data: c });
    }

    function addGeneratorMesh(g) {
        if (!g.Placed) { return; }   // 未放置的产生器不渲染（X/Y = -1）
        const mesh = new THREE.Mesh(
            buildStarGeometry(),
            new THREE.MeshLambertMaterial({ color: 0xffc800 })
        );
        mesh.position.set(g.X + 0.5, ENTITY_BASE_Y + GEN_H / 2, g.Y + 0.5);
        mesh.name = 'gen-' + g.Id;
        scene.add(mesh);
        entityMeshes.push(mesh);
        entityInfo.set(mesh, { kind: 'generator', data: g });
    }

    // 全量重建（命令/初始加载后：结构可能变化）
    function buildEntities(s) {
        for (let i = entityMeshes.length - 1; i >= 0; i--) { removeEntityMesh(entityMeshes[i]); }
        for (let i = 0; i < s.Customers.length; i++) { addCustomerMesh(s.Customers[i]); }
        for (let i = 0; i < s.Generators.length; i++) { addGeneratorMesh(s.Generators[i]); }
    }

    // ==================== 移动动画（单元 7）：恒加速度 0.2s（起止速度 0，先加速后减速） ====================
    const MOVE_DUR_MS = 200;

    function animTo(mesh, to) {
        mesh.userData.anim = { from: mesh.position.clone(), to: to.clone(), t0: performance.now() };
    }

    function updateEntityAnimations() {
        for (let i = 0; i < entityMeshes.length; i++) {
            const m = entityMeshes[i];
            const a = m.userData.anim;
            if (!a) { continue; }
            const t = (performance.now() - a.t0) / MOVE_DUR_MS;
            if (t >= 1) { m.position.copy(a.to); m.userData.anim = null; }
            else {
                // 恒加速度位移：u≤0.5 加速段 p=2u²，u>0.5 减速段 p=1-2(1-u)²
                const p = t <= 0.5 ? 2 * t * t : 1 - 2 * (1 - t) * (1 - t);
                m.position.lerpVectors(a.from, a.to, p);
            }
        }
    }

    // 差量同步（播放推帧后）：增删/形状颜色变化重建，位置变化触发 0.2s 恒加速度动画
    function syncEntities(s) {
        const cMeshes = {}, gMeshes = {};
        for (let i = 0; i < entityMeshes.length; i++) {
            const info = entityInfo.get(entityMeshes[i]);
            if (!info) { continue; }
            if (info.kind === 'customer') { cMeshes[info.data.Id] = entityMeshes[i]; }
            else { gMeshes[info.data.Id] = entityMeshes[i]; }
        }
        const wantC = {}, wantG = {};
        for (let i = 0; i < s.Customers.length; i++) { wantC[s.Customers[i].Id] = true; }
        for (let i = 0; i < s.Generators.length; i++) { wantG[s.Generators[i].Id] = true; }
        for (const id in cMeshes) { if (!wantC[id]) { removeEntityMesh(cMeshes[id]); } }
        for (const id in gMeshes) { if (!wantG[id]) { removeEntityMesh(gMeshes[id]); } }
        for (let i = 0; i < s.Customers.length; i++) {
            const c = s.Customers[i];
            const m = cMeshes[c.Id];
            if (!m) { addCustomerMesh(c); continue; }
            const info = entityInfo.get(m);
            if (info.data.MarkerChar !== c.MarkerChar || info.data.MarkerColor !== c.MarkerColor) {
                removeEntityMesh(m); addCustomerMesh(c); continue;   // 标识符变化 → 重建
            }
            info.data = c;   // 详情卡数据同步
            const gx = Math.round(m.position.x - 0.5), gy = Math.round(m.position.z - 0.5);
            if (gx !== c.X || gy !== c.Y) {
                animTo(m, new THREE.Vector3(c.X + 0.5, ENTITY_BASE_Y + CUSTOMER_H / 2, c.Y + 0.5));
            }
        }
        for (let i = 0; i < s.Generators.length; i++) {
            const g = s.Generators[i];
            const m = gMeshes[g.Id];
            if (!m) { addGeneratorMesh(g); continue; }
            if (!g.Placed) { removeEntityMesh(m); continue; }   // 已放置→未放置（mapsize 清位）：立刻取下入池
            entityInfo.get(m).data = g;
            if (g.Placed) {
                const gx = Math.round(m.position.x - 0.5), gy = Math.round(m.position.z - 0.5);
                if (gx !== g.X || gy !== g.Y) {
                    animTo(m, new THREE.Vector3(g.X + 0.5, ENTITY_BASE_Y + GEN_H / 2, g.Y + 0.5));
                }
            }
        }
    }

    // 贴地轨迹线：移动开始时绘制（起始格中心 → 目标格中心），下帧更新时整组清除重建
    let moveLines = null;
    function updateMoveLines(moves) {
        if (moveLines) {
            scene.remove(moveLines);
            moveLines.geometry.dispose();
            moveLines = null;
        }
        if (!moves || moves.length === 0) { return; }
        const verts = [];
        for (let i = 0; i < moves.length; i++) {
            const m = moves[i];
            verts.push(m.FromX + 0.5, 0.03, m.FromY + 0.5, m.ToX + 0.5, 0.03, m.ToY + 0.5);
        }
        const geo = new THREE.BufferGeometry();
        geo.setAttribute('position', new THREE.Float32BufferAttribute(verts, 3));
        moveLines = new THREE.LineSegments(geo, new THREE.LineBasicMaterial({
            color: 0x89dceb, transparent: true, opacity: 0.9
        }));
        scene.add(moveLines);
    }

    // ==================== 交互倒计时浮层（顾客交互中显示剩余帧） ====================
    // 彩色条填充（剩余比例）+ 数字 "剩余/总"，浮于顾客柱顶上方；pointer-events:none 不挡拾取
    const cdBox = document.getElementById('cd-timers');
    const cdTimers = new Map();   // customerId → { root, fill, num }
    let lastState = null;

    function projectToScreen(v) {
        camera.updateMatrixWorld();   // 强制刷新本帧相机矩阵：否则投影滞后一帧，旋转视角时倒计时条位置差明显
        const p = v.clone().project(camera);
        return { x: (p.x + 1) / 2 * window.innerWidth, y: (-p.y + 1) / 2 * window.innerHeight };
    }

    function updateCountdownTimers(s) {
        const active = new Set();
        for (let i = 0; i < s.Customers.length; i++) {
            const c = s.Customers[i];
            if (!c.InteractionId || !c.InteractionRemaining || !c.InteractionTotal) { continue; }
            active.add(c.Id);
            let t = cdTimers.get(c.Id);
            if (!t) {
                const root = document.createElement('div');
                root.className = 'cd-timer';
                const fill = document.createElement('div');
                fill.className = 'cd-fill';
                const num = document.createElement('span');
                num.className = 'cd-num';
                root.appendChild(fill);
                root.appendChild(num);
                cdBox.appendChild(root);
                t = { root: root, fill: fill, num: num };
                cdTimers.set(c.Id, t);
            }
            t.fill.style.width = (c.InteractionRemaining / c.InteractionTotal * 100).toFixed(1) + '%';
            t.num.textContent = c.InteractionRemaining + '/' + c.InteractionTotal;
            const sp = projectToScreen(new THREE.Vector3(c.X + 0.5, ENTITY_BASE_Y + CUSTOMER_H + 0.35, c.Y + 0.5));
            t.root.style.transform = 'translate(' + (sp.x - 38).toFixed(0) + 'px,' + (sp.y - 10).toFixed(0) + 'px)';
            t.root.style.display = 'block';
        }
        for (const pair of cdTimers) {
            if (!active.has(pair[0])) { pair[1].root.style.display = 'none'; }
        }
    }

    // ==================== 点击拾取 + 详情卡 ====================
    const detailCard = document.getElementById('detail-card');
    const dcBody = document.getElementById('dc-body');
    document.getElementById('dc-close').addEventListener('click', function () {
        detailCard.style.display = 'none';
    });

    let downPos = null;
    renderer.domElement.addEventListener('pointerdown', function (e) {
        // 移动模式：右键取消（该模式下右键平移已禁用，不会误触发 OrbitControls）
        if (e.button === 2 && placeMode === 'move') {
            e.preventDefault();
            exitPlaceMode();
            appendLog(['[移动] 已取消']);
            return;
        }
        downPos = { x: e.clientX, y: e.clientY };
    });
    window.addEventListener('keydown', function (e) {
        if (e.key === 'Escape' && placeMode) {
            exitPlaceMode();
            appendLog(['[放置] 已取消']);
        }
    });
    renderer.domElement.addEventListener('click', function (e) {
        if (!downPos) { return; }
        const dx = e.clientX - downPos.x, dy = e.clientY - downPos.y;
        downPos = null;
        if (dx * dx + dy * dy > 25) { return; }   // 位移 > 5px 视为拖拽平移，不算点击
        updatePointer(e);
        // 放置模式：左键在基准面网格上放置（优先于拾取），不退出模式
        if (placeMode) {
            const cell = groundCell(e);
            if (cell) { placeAtCell(cell); }
            return;
        }
        raycaster.setFromCamera(pointer, camera);
        const hits = raycaster.intersectObjects(entityMeshes, false);
        if (hits.length === 0) { detailCard.style.display = 'none'; return; }
        const info = entityInfo.get(hits[0].object);
        if (info) { showDetailCard(info); }
    });

    // 构建单张详情卡（isPeer = 同格顾客副卡）；产生器附交互方案列表
    function buildDetailCard(info, isPeer) {
        const card = document.createElement('div');
        card.className = 'dc-card';
        const rows = [];
        if (info.kind === 'customer') {
            const c = info.data;
            rows.push(['ID', c.Id]);
            rows.push(['位置', '(' + c.X + ', ' + c.Y + ')']);
            rows.push(['搜索半径', c.Radius]);
            rows.push(['速度', c.Speed]);
            const hasTgt = c.TargetX !== null && c.TargetX !== undefined && c.TargetY !== null && c.TargetY !== undefined;
            rows.push(['目标', hasTgt ? '(' + c.TargetX + ', ' + c.TargetY + ')' : '空闲']);
            rows.push(['交互', c.InteractionId ? c.InteractionId + ' · 方案#' + (c.InteractionSchemeIndex + 1) + ' · 剩余' + c.InteractionRemaining + '帧' : '无']);
            rows.push(['标识符', SHAPE_NAMES[c.MarkerChar] + ' · ' + (COLOR_NAMES[c.MarkerColor] || c.MarkerColor)]);
            if (c.Vector) {
                const parts = [];
                for (const k in c.Vector) { parts.push(k + ' ' + (+c.Vector[k]).toFixed(1)); }
                rows.push(['倾向向量', parts.join('  ')]);
            }
            const title = document.createElement('div');
            title.className = 'dc-title';
            title.textContent = (isPeer ? '同格 · ' : '') + '顾客 ' + c.Id;
            card.appendChild(title);
        } else {
            const g = info.data;
            rows.push(['ID', g.Id]);
            rows.push(['位置', '(' + g.X + ', ' + g.Y + ')']);
            rows.push(['范围', g.Range]);
            if (g.Rules && g.Rules.length > 0) {
                const parts = [];
                for (let i = 0; i < g.Rules.length; i++) {
                    const r = g.Rules[i];
                    parts.push(r.Element + ':' + r.Dimension + ':' + r.Weight);
                }
                rows.push(['氛围算法', parts.join('  ')]);
            } else {
                rows.push(['氛围算法', '无']);
            }
            rows.push(['交互方案数', g.InteractionCount]);
            const title = document.createElement('div');
            title.className = 'dc-title';
            title.textContent = '产生器 ' + g.Id;
            card.appendChild(title);
        }
        const body = document.createElement('div');
        for (let i = 0; i < rows.length; i++) {
            const row = document.createElement('div');
            row.className = 'dc-row';
            const k = document.createElement('span');
            k.className = 'k';
            k.textContent = rows[i][0] + '：';
            row.appendChild(k);
            row.appendChild(document.createTextNode(rows[i][1]));
            body.appendChild(row);
        }
        card.appendChild(body);
        // 产生器：具体交互方案列表
        if (info.kind === 'generator' && info.data.Schemes && info.data.Schemes.length > 0) {
            const sec = document.createElement('div');
            sec.className = 'dc-sec';
            sec.textContent = '交互方案';
            card.appendChild(sec);
            for (let i = 0; i < info.data.Schemes.length; i++) {
                const sch = info.data.Schemes[i];
                const parts = [];
                if (sch.Trigger) {
                    const t = [];
                    for (const k in sch.Trigger) { t.push(k + ' ' + sch.Trigger[k]); }
                    parts.push('触发 ' + t.join('  '));
                }
                if (sch.Effect) {
                    const e = [];
                    for (const k in sch.Effect) { e.push(k + ':' + sch.Effect[k]); }
                    parts.push('影响 ' + e.join('  '));
                }
                parts.push(sch.Duration + ' 帧');
                const div = document.createElement('div');
                div.className = 'dc-scheme';
                div.textContent = '方案' + (i + 1) + '：' + parts.join(' | ');
                card.appendChild(div);
            }
        }
        // 回收按钮：顾客回回收池（cust recycle）、产生器取消放置保留注册（gen unplace）；删除语义仅在管理页面保留
        // play 模式隐藏回收/移动：顾客为动态实体（管理操作仅编辑模式）；黑名单产生器（关卡预置）同隐藏（后端已拦截，前端引导性隐藏）
        // 非黑名单产生器 play 模式保留（play 放置不入黑名单，可回收/移动）
        const isPlayMode = lastState && lastState.Mode === 'play';
        const isBlGen = info.kind === 'generator' && isPlayMode
            && lastState.BlacklistGenerators
            && lastState.BlacklistGenerators.indexOf(info.data.Id) >= 0;
        const hideBtn = info.kind === 'customer' ? isPlayMode : isBlGen;
        if ((!isPeer || info.kind === 'customer') && !hideBtn) {
            const recBtn = document.createElement('button');
            recBtn.className = 'dc-rec';
            recBtn.textContent = info.kind === 'customer' ? '回收顾客' : '回收产生器';
            recBtn.addEventListener('click', function () {
                detailCard.style.display = 'none';
                runCommand(info.kind === 'customer'
                    ? 'cust recycle ' + info.data.Id
                    : 'gen unplace ' + info.data.Id);
            });
            card.appendChild(recBtn);
            // 移动按钮（显示逻辑同删除）：进入选格模式，左键目标格瞬移（外观/默认位置不变）
            const mvBtn = document.createElement('button');
            mvBtn.className = 'dc-mv';
            mvBtn.textContent = '移动';
            mvBtn.addEventListener('click', function () {
                detailCard.style.display = 'none';
                moveTarget = { kind: info.kind, data: info.data };
                if (placeMode) { exitPlaceMode(); }
                enterPlaceMode('move');
            });
            card.appendChild(mvBtn);
        }
        return card;
    }

    // 主卡 + 同格其他顾客的副卡（放在下方）
    function showDetailCard(info) {
        dcBody.textContent = '';
        dcBody.appendChild(buildDetailCard(info, false));
        if (info.kind === 'customer' && lastState) {
            const c = info.data;
            for (let i = 0; i < lastState.Customers.length; i++) {
                const cc = lastState.Customers[i];
                if (cc.Id !== c.Id && cc.X === c.X && cc.Y === c.Y) {
                    dcBody.appendChild(buildDetailCard({ kind: 'customer', data: cc }, true));
                }
            }
        }
        detailCard.style.display = 'block';
    }

    // ==================== 交互面板（单元 5）：控制命令 + 底部日志区 ====================
    const logList = document.getElementById('loglist');

    // 日志行按前缀/关键词分类着色（CSS 预置类）
    function logClass(line) {
        if (line.indexOf('[错误]') >= 0) { return 'log-error'; }
        if (line.indexOf('[重置]') >= 0 || line.indexOf('[preset]') >= 0) { return 'log-title'; }
        if (line.indexOf('[交互]') >= 0 || line.indexOf('触发:') >= 0 || line.indexOf('结算') >= 0) { return 'log-interact'; }
        if (line.indexOf('[移动]') >= 0 || line.indexOf('移动') >= 0) { return 'log-move'; }
        if (line.indexOf('倾向') >= 0) { return 'log-decision'; }
        if (line.indexOf('──') >= 0) { return 'log-title'; }
        return 'log-line';
    }

    function appendLog(lines) {
        if (!lines || lines.length === 0) { return; }
        for (let i = 0; i < lines.length; i++) {
            const div = document.createElement('div');
            div.className = logClass(lines[i]);
            div.textContent = lines[i];
            logList.appendChild(div);
        }
        while (logList.childNodes.length > 500) { logList.removeChild(logList.firstChild); }   // 防堆积
        logList.scrollTop = logList.scrollHeight;
    }

    // 命令执行（重置/预设/恢复）：POST /api/command → 日志行 + 快照刷新
    function runCommand(cmd) {
        fetch('/api/command?c=' + encodeURIComponent(cmd), { method: 'POST' })
            .then(function (r) { return r.json(); })
            .then(function (s) {
                if (!s.Success) { appendLog(['[错误] ' + (s.Message || '命令执行失败')]); return; }
                appendLog(s.LogLines || []);
                applyState(s);
                rebuildMg(s);
            })
            .catch(function (e) { appendLog(['[错误] 请求失败 ' + e.message]); });
    }

    document.getElementById('btn-preset').addEventListener('click', function () {
        // 预设段确认框：确认后把当前动态段并入预设段（标记移到日志末尾，reset 时一并保留重放）
        const ok = window.confirm('确认将当前状态保存为预设段？\n当前动态段将并入预设段，点「恢复」时一并保留并自动重放。');
        if (ok) { runCommand('preset mark'); }
    });
    document.getElementById('btn-recover').addEventListener('click', function () { runCommand('reset'); });
    document.getElementById('btn-mode-play').addEventListener('click', function () { runCommand('mode play'); });
    document.getElementById('btn-mode-edit').addEventListener('click', function () { runCommand('mode edit'); });
    document.getElementById('btn-level-save').addEventListener('click', function () {
        const n = document.getElementById('mg-lname').value.trim();
        if (!n) { appendLog(['[错误] 请输入关卡名']); return; }
        runCommand('level save ' + n);
        document.getElementById('mg-lname').value = '';
    });
    document.getElementById('btn-mapsize').addEventListener('click', function () {
        const w = parseInt(document.getElementById('mg-w').value, 10);
        const h = parseInt(document.getElementById('mg-h').value, 10);
        if (!w || !h) { appendLog(['[错误] 请输入宽和高']); return; }
        const ok = window.confirm('确认将地图调整为 ' + w + '×' + h + '？\n元素将回收进库存、顾客移入回收池（产生器位置清空、注册保留，维度与卷积核保留），供重新放置。');
        if (ok) { runCommand('mapsize ' + w + ' ' + h); }
    });
    // 维度卷积核管理：修改（逗号分隔扁平数组）/ 重置默认 3×3 全 1（省略核参数）
    document.getElementById('btn-kernel-set').addEventListener('click', function () {
        const dim = document.getElementById('mg-kdim').value;
        const arr = document.getElementById('mg-karr').value.trim();
        if (!dim) { appendLog(['[错误] 请先选择维度']); return; }
        if (!arr) { appendLog(['[错误] 请输入核数组（逗号分隔扁平数组）']); return; }
        runCommand('dim kernel ' + dim + ' ' + arr);
        document.getElementById('mg-karr').value = '';
    });
    document.getElementById('btn-kernel-reset').addEventListener('click', function () {
        const dim = document.getElementById('mg-kdim').value;
        if (!dim) { appendLog(['[错误] 请先选择维度']); return; }
        runCommand('dim kernel ' + dim);   // 省略核参数 = 重置默认 3×3 全 1
    });
    document.getElementById('mg-kdim').addEventListener('change', function () {
        if (lastState) { refreshKernelPanel(lastState); }
    });

    // ==================== 管理表单（单元 6）：顾客/产生器 CRUD ====================
    // 全部操作复用 POST /api/command（REPL 命令套壳）：cust add/remove、gen add/place/range/scheme/remove

    // 卷积核面板：显示所选维度当前核数组（无选择/无核数据时提示）
    function refreshKernelPanel(s) {
        const cur = document.getElementById('mg-kernel-cur');
        const dim = document.getElementById('mg-kdim').value;
        if (!dim) { cur.textContent = '选择维度查看当前卷积核'; return; }
        const k = s.Kernels ? s.Kernels[dim] : null;
        if (k) {
            const size = Math.round(Math.sqrt(k.length));
            cur.textContent = dim + ' 当前核 ' + size + '×' + size + '：' + k.join(',');
        } else {
            cur.textContent = dim + ' 无核数据';
        }
    }

    function esc(s) { return String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;'); }

    // 重建管理列表 + 产生器选择器（命令成功/初始加载后调用）
    function rebuildMg(s) {
        // 模式按钮态：高亮当前模式；游玩模式禁用 预设/保存关卡（服务端同样拦截）；恢复按钮两模式可用（play 重置轻量恢复，edit 重置回关卡预设）
        const isPlay = s.Mode === 'play';
        // play 模式隐藏不可用管理面板：地图大小/卷积核/顾客整区隐藏（服务端全部拦截）；
        // 产生器区仅保留 选择+放置+列表（创建/配置表单 .mg-edit-only 隐藏，放置是游玩模式设计内功能）；
        // 地格元素区仅隐藏库存调整行（选格/编辑/添加/元素池保留：elem take 部分保护与 elem place 放行）；edit 模式全部恢复
        ['mg-size', 'mg-kernel', 'mg-cust'].forEach(function (id) {
            document.getElementById(id).style.display = isPlay ? 'none' : '';
        });
        var editOnlyEls = document.querySelectorAll('.mg-edit-only');
        for (var ei = 0; ei < editOnlyEls.length; ei++) { editOnlyEls[ei].style.display = isPlay ? 'none' : ''; }
        document.getElementById('inv-edit-row').style.display = isPlay ? 'none' : '';
        document.getElementById('btn-mode-play').classList.toggle('placing', isPlay);
        document.getElementById('btn-mode-edit').classList.toggle('placing', !isPlay);
        document.getElementById('btn-preset').disabled = isPlay;
        document.getElementById('btn-recover').disabled = false;
        document.getElementById('btn-level-save').disabled = isPlay;
        document.getElementById('btn-mapsize').disabled = isPlay;
        document.getElementById('mg-size-cur').textContent =
            '当前 ' + s.Width + '×' + s.Height + '；调整后：元素回收进库存、顾客移入回收池、产生器位置清空（注册保留），供重新放置';
        document.getElementById('mg-ex').max = s.Width - 1;
        document.getElementById('mg-ey').max = s.Height - 1;
        // 维度卷积核面板：下拉选维度 → 显示当前核；修改/重置（服务端同样拦截）
        const ksel = document.getElementById('mg-kdim');
        const kprev = ksel.value;
        ksel.innerHTML = s.Dimensions.map(function (d) { return '<option value="' + esc(d) + '">' + esc(d) + '</option>'; }).join('');
        if (s.Dimensions.some(function (d) { return d === kprev; })) { ksel.value = kprev; }
        refreshKernelPanel(s);
        document.getElementById('btn-kernel-set').disabled = isPlay;
        document.getElementById('btn-kernel-reset').disabled = isPlay;
        // 规则下拉选项：元素名（现有规则 + 地格元素名去重）+ 维度（快照维度列表）
        const dlEls = document.getElementById('dl-elements');
        const seen = {};
        const els = [];
        for (let i = 0; i < s.Generators.length; i++) {
            const rules = s.Generators[i].Rules || [];
            for (let j = 0; j < rules.length; j++) {
                if (!seen[rules[j].Element]) { seen[rules[j].Element] = true; els.push(rules[j].Element); }
            }
        }
        if (s.Elements) {
            for (const key in s.Elements) {
                for (const n in s.Elements[key]) {
                    if (!seen[n]) { seen[n] = true; els.push(n); }
                }
            }
        }
        dlEls.innerHTML = els.map(function (e) { return '<option value="' + esc(e) + '"></option>'; }).join('');
        document.getElementById('dl-dims').innerHTML =
            s.Dimensions.map(function (d) { return '<option value="' + esc(d) + '"></option>'; }).join('');
        const custList = document.getElementById('cust-list');
        if (s.Customers.length === 0) {
            custList.innerHTML = '<div class="mg-empty">（无顾客）</div>';
        } else {
            custList.innerHTML = s.Customers.map(function (c) {
                const vec = Object.keys(c.Vector).map(function (k) { return k + ':' + c.Vector[k]; }).join(' ');
                return '<div class="mg-item"><span class="mg-txt">' + esc(c.Id) + ' @(' + c.X + ',' + c.Y + ') r' + c.Radius
                    + ' 停滞' + (c.StallFrames || 1) + '帧 | ' + esc(vec)
                    + '</span>' + (isPlay ? '' : '<button class="mg-del" data-cmd="cust remove ' + esc(c.Id) + '" title="删除">×</button>') + '</div>';
            }).join('');
        }
        // 顾客回收池：mapsize 清板时移入，点「放置」放回地图（cust place；仅编辑模式，游玩模式服务端拦截）
        const custPoolList = document.getElementById('cust-pool-list');
        const cpool = s.CustomerPool || [];
        if (cpool.length === 0) {
            custPoolList.innerHTML = '<div class="mg-empty">（回收池空）</div>';
        } else {
            custPoolList.innerHTML = cpool.map(function (c) {
                const vec = Object.keys(c.Vector).map(function (k) { return k + ':' + c.Vector[k]; }).join(' ');
                return '<div class="mg-item"><span class="mg-txt">' + esc(c.Id) + ' 原(' + c.X + ',' + c.Y + ') r' + c.Radius
                    + ' 停滞' + (c.StallFrames || 1) + '帧 | ' + esc(vec)
                    + '</span><button class="mg-place" data-pkind="cust" data-pid="' + esc(c.Id)
                    + '" title="放回地图"' + (isPlay ? ' disabled' : '') + '>放置</button></div>';
            }).join('');
        }
        const genList = document.getElementById('gen-list');
        const sel = document.getElementById('mg-gen-sel');
        const prev = sel.value;
        sel.innerHTML = s.Generators.map(function (g) {
            return '<option value="' + esc(g.Id) + '">' + esc(g.Id) + '</option>';
        }).join('');
        if (s.Generators.some(function (g) { return g.Id === prev; })) { sel.value = prev; }
        if (s.Generators.length === 0) {
            genList.innerHTML = '<div class="mg-empty">（无产生器）</div>';
        } else {
            genList.innerHTML = s.Generators.map(function (g) {
                const rules = (g.Rules || []).map(function (r) { return r.Element + '→' + r.Dimension + '×' + r.Weight; }).join(', ');
                const schs = (g.Schemes || []).map(function (sc, i) {
                    const trig = Object.keys(sc.Trigger).map(function (k) { return k + ':' + sc.Trigger[k]; }).join(',');
                    const eff = Object.keys(sc.Effect).map(function (k) { return k + ':' + sc.Effect[k]; }).join(',');
                    const rw = Object.keys(sc.Reward || {}).map(function (k) { return k + ':' + sc.Reward[k]; }).join(',');
                    return '[' + (sc.Id || (i + 1)) + ']' + trig + '→' + eff + '×' + sc.Duration + '帧' + (rw ? ' 收' + rw : '');
                }).join(' ');
                return '<div class="mg-item"><span class="mg-txt">' + esc(g.Id) + ' range' + g.Range
                    + ' @' + (g.Placed ? '(' + g.X + ',' + g.Y + ')' : '未放置')
                    + ' | ' + esc(rules)
                    + (schs ? '<br>方案 ' + esc(schs) : '')
                    // play 模式隐藏删除按钮（仅前端，后端白名单仍拦截）；放置按钮保留（游玩可放置）
                    + '</span>' + (isPlay ? '' : '<button class="mg-del" data-cmd="gen remove ' + esc(g.Id) + '" title="删除">×</button>')
                    + (g.Placed ? '' : '<button class="mg-place" data-pkind="gen" data-pid="' + esc(g.Id) + '" title="放回地图">放置</button>')
                    + '</div>';
            }).join('');
        }
        // 地格元素列表：该格元素的可编辑行（元素名 combobox + 数量），修改自动同步（set 命令，0 = 移除）
        const eleList = document.getElementById('ele-list');
        const ex = vali('mg-ex'), ey = vali('mg-ey');
        if (ex === null || ey === null || ex < 0 || ex >= mapW || ey < 0 || ey >= mapH) {
            eleList.innerHTML = '<div class="mg-empty">点「选择格子」或输入坐标后编辑该格元素</div>';
        } else {
            const cell = s.Elements ? s.Elements[ex + ',' + ey] : null;
            const names = cell ? Object.keys(cell).sort() : [];
            if (names.length === 0) {
                eleList.innerHTML = '<div class="mg-empty">(' + ex + ', ' + ey + ') 无元素，用下方表单添加</div>';
            } else {
                eleList.innerHTML = names.map(function (n) {
                    return '<div class="mg-item ele-row">'
                        + '<input class="inp ele-name" list="dl-elements" value="' + esc(n) + '">'
                        + '<input class="inp ele-cnt" type="number" min="0" value="' + cell[n] + '">'
                        + '<button class="mg-del" data-cmd="elem take ' + ex + ' ' + ey + ' ' + esc(n)
                        + ' ' + cell[n] + '" title="移除回池">×</button></div>';
                }).join('');
                // 改数量 / 改名自动同步（重建后重新绑定）：减少的部分回收进池（编辑=库存 / 游玩=关卡元素池），不丢弃
                const rows = eleList.querySelectorAll('.ele-row');
                for (let i = 0; i < rows.length; i++) {
                    const nameInp = rows[i].querySelector('.ele-name');
                    const cntInp = rows[i].querySelector('.ele-cnt');
                    const oldName = nameInp.value;
                    cntInp.addEventListener('change', function () {
                        const q = parseInt(cntInp.value, 10);
                        if (isNaN(q) || q < 0) { cntInp.value = cell[oldName] || 0; return; }
                        const old = cell[oldName] || 0;
                        if (q === old) { return; }
                        if (q < old) {
                            // 减少：多出的数量回收进池（elem take 回当前池），数量同步
                            runCommand('elem take ' + ex + ' ' + ey + ' ' + nameInp.value + ' ' + (old - q));
                        } else {
                            runCommand('set ' + ex + ' ' + ey + ' ' + nameInp.value + ' ' + q);
                        }
                    });
                    nameInp.addEventListener('change', function () {
                        const newName = nameInp.value.trim();
                        if (newName === oldName) { return; }
                        const q = parseInt(cntInp.value, 10) || 0;
                        const old = cell[oldName] || 0;
                        if (old > 0) { runCommand('elem take ' + ex + ' ' + ey + ' ' + oldName + ' ' + old); }   // 删旧回池
                        if (newName && q > 0) { runCommand('set ' + ex + ' ' + ey + ' ' + newName + ' ' + q); }
                    });
                }
            }
        }
        // 元素池：编辑=库存（mapsize 回收进/level save 并入）/ 游玩=关卡元素池；点「放置」从池取 1 放回地图
        const elePoolList = document.getElementById('ele-pool-list');
        const poolSrc = isPlay ? (s.Pool || {}) : (s.Inventory || {});
        const poolKeys = Object.keys(poolSrc).sort();
        document.getElementById('ele-pool-title').textContent = isPlay
            ? '游玩元素池（关卡加载后可用），点「放置」回地图（每次 1 个）'
            : (s.CurrentLevel
                ? '关卡元素池（加载自 elements，随关卡同步），点「放置」回地图（每次 1 个）'
                : '编辑库存（数量可输负数=减少，不足拒绝；mapsize 回收进），点「放置」回地图（每次 1 个）');
        document.getElementById('btn-inv-apply').disabled = isPlay;   // 库存调整仅编辑模式（游玩模式服务端拦截）
        if (poolKeys.length === 0) {
            elePoolList.innerHTML = '<div class="mg-empty">（池空）</div>';
        } else {
            elePoolList.innerHTML = poolKeys.map(function (k) {
                return '<div class="mg-item"><span class="mg-txt">' + esc(k) + ' ×' + poolSrc[k]
                    + '</span><button class="mg-place" data-pkind="elem" data-pid="' + esc(k)
                    + '" title="从池取 1 个放置">放置</button></div>';
            }).join('');
        }
        // 关卡列表：保存/加载入口（level save/list/load），加载后列表随快照刷新（★标记当前关卡）
        const levelList = document.getElementById('level-list');
        const levels = s.Levels || [];
        if (levels.length === 0) {
            levelList.innerHTML = '<div class="mg-empty">暂无关卡，输入名称保存当前状态</div>';
        } else {
            levelList.innerHTML = levels.map(function (n) {
                const cur = s.CurrentLevel === n ? ' <span class="mg-cur">★当前</span>' : '';
                const loadBtn = '<button class="btn small" data-level="' + esc(n) + '">加载</button>';
                return '<div class="mg-item"><span class="mg-txt">' + esc(n) + cur
                    + '</span>' + loadBtn + '</div>';
            }).join('');
            const lbtns = levelList.querySelectorAll('[data-level]');
            for (let i = 0; i < lbtns.length; i++) {
                lbtns[i].addEventListener('click', function () {
                    runCommand('level load ' + lbtns[i].getAttribute('data-level'));
                });
            }
        }
        // 列表内删除按钮（事件委托）
        [custList, genList, eleList].forEach(function (list) {
            const dels = list.querySelectorAll('.mg-del');
            for (let i = 0; i < dels.length; i++) {
                dels[i].addEventListener('click', function () { runCommand(dels[i].getAttribute('data-cmd')); });
            }
        });
        // 池/未放置放置按钮（事件委托）：点击进入放置模式（placeTarget 记忆目标），再次点击取消
        [custPoolList, elePoolList, genList].forEach(function (list) {
            const pbs = list.querySelectorAll('.mg-place');
            for (let i = 0; i < pbs.length; i++) {
                pbs[i].addEventListener('click', function () {
                    const kind = pbs[i].getAttribute('data-pkind');
                    const pid = pbs[i].getAttribute('data-pid');
                    if (placeMode === kind && placeTarget && placeTarget.kind === kind && placeTarget.id === pid) {
                        exitPlaceMode();
                        return;
                    }
                    if (placeMode) { exitPlaceMode(); }
                    placeTarget = { kind: kind, id: pid };
                    const ons = document.querySelectorAll('.mg-place.on');
                    for (let j = 0; j < ons.length; j++) { ons[j].classList.remove('on'); }
                    pbs[i].classList.add('on');
                    enterPlaceMode(kind);
                });
            }
        });
    }

    function val(id) { return document.getElementById(id).value.trim(); }
    function vali(id) { return parseInt(document.getElementById(id).value, 10); }

    // 顾客倾向向量：注册字典模式（维度+值 分框逐条添加，提交时拼接）
    const vecPreview = document.getElementById('vec-preview');
    let pendingVector = [];

    function renderVec() {
        if (pendingVector.length === 0) {
            vecPreview.innerHTML = '<div class="mg-empty">（未添加倾向）</div>';
            return;
        }
        vecPreview.innerHTML = pendingVector.map(function (v, i) {
            return '<div class="mg-item"><span class="mg-txt">' + esc(v[0]) + ':' + v[1]
                + '</span><button class="mg-del" data-i="' + i + '" title="移除">×</button></div>';
        }).join('');
        const dels = vecPreview.querySelectorAll('.mg-del');
        for (let i = 0; i < dels.length; i++) {
            dels[i].addEventListener('click', function () {
                pendingVector.splice(parseInt(dels[i].getAttribute('data-i'), 10), 1);
                renderVec();
            });
        }
    }

    document.getElementById('btn-vec-add').addEventListener('click', function () {
        const dim = val('mg-cvd'), v = parseFloat(document.getElementById('mg-cvv').value);
        if (!dim || isNaN(v)) { appendLog(['[错误] 倾向需填写维度/数值']); return; }
        pendingVector.push([dim, v]);
        document.getElementById('mg-cvd').value = '';
        document.getElementById('mg-cvv').value = '';
        renderVec();
    });

    // ==================== 放置模式（单元 6 增强）：鼠标选格 + 左键放置 ====================
    // 绿色高亮格（半透明面 + 边框）跟随鼠标；左键放置；再次点击按钮退出
    const placeHighlight = new THREE.Mesh(
        new THREE.PlaneGeometry(1, 1),
        new THREE.MeshBasicMaterial({ color: 0x2ecc71, transparent: true, opacity: 0.38, depthWrite: false })
    );
    placeHighlight.rotation.x = -Math.PI / 2;
    placeHighlight.position.set(0, 0.025, 0);
    placeHighlight.renderOrder = 100;
    placeHighlight.visible = false;
    scene.add(placeHighlight);
    const placeBorder = new THREE.LineSegments(
        new THREE.EdgesGeometry(new THREE.PlaneGeometry(1, 1)),
        new THREE.LineBasicMaterial({ color: 0x2ecc71 })
    );
    placeBorder.rotation.x = -Math.PI / 2;
    placeBorder.position.set(0, 0.026, 0);
    placeBorder.renderOrder = 101;
    placeBorder.visible = false;
    scene.add(placeBorder);

    let placeMode = null;   // null | 'cust' | 'gen' | 'elem' | 'move'
    let moveTarget = null;  // 移动模式目标实体 { kind: 'customer'|'generator', data }（详情卡「移动」按钮进入）
    let placeTarget = null; // 池/未放置列表放置目标 { kind: 'gen'|'elem'|'cust', id }（点击「放置」按钮时记忆）
    const placeBtns = {
        cust: document.getElementById('btn-cust-add'),
        gen: document.getElementById('btn-gen-place'),
        elem: document.getElementById('btn-ele-pick')
    };

    function exitPlaceMode() {
        placeMode = null;
        moveTarget = null;
        placeTarget = null;
        controls.mouseButtons.RIGHT = THREE.MOUSE.PAN;   // 恢复右键平移
        placeHighlight.visible = false;
        placeBorder.visible = false;
        placeBtns.cust.textContent = '放置顾客';
        placeBtns.gen.textContent = '放置';
        placeBtns.elem.textContent = '选择格子';
        placeBtns.cust.classList.remove('placing');
        placeBtns.gen.classList.remove('placing');
        placeBtns.elem.classList.remove('placing');
        const ons = document.querySelectorAll('.mg-place.on');
        for (let i = 0; i < ons.length; i++) { ons[i].classList.remove('on'); }
    }

    function enterPlaceMode(type) {
        placeMode = type;
        placeBtns.cust.classList.remove('placing');
        placeBtns.gen.classList.remove('placing');
        placeBtns.elem.classList.remove('placing');
        if (placeBtns[type]) {   // move 模式无常驻按钮（由详情卡按钮进入）
            placeBtns[type].classList.add('placing');
            placeBtns[type].textContent = type === 'elem' ? '取消选择' : '取消放置';
        }
        // 移动模式禁用右键平移（右键 = 取消），其余模式保持右键平移
        if (type === 'move') { controls.mouseButtons.RIGHT = null; }
        const tgt = placeTarget;
        if (tgt) {
            appendLog([tgt.kind === 'gen' ? '[放置] 产生器 ' + tgt.id + ' 待放置：左键选格，放置后自动退出；再次点击按钮取消'
                : tgt.kind === 'elem' ? '[放置] 元素 ' + tgt.id + ' 从池取 1 个放置：左键可连续放置（每次 1 个），再次点击按钮取消'
                : '[放置] 顾客 ' + tgt.id + ' 从回收池放回地图：左键选格，放置后自动退出；再次点击按钮取消']);
            return;
        }
        appendLog([type === 'elem'
            ? '[元素] 移动鼠标选择地格（绿色高亮），左键选定该格'
            : type === 'move'
                ? '[移动] 左键选择目标格（瞬移），右键或 ESC 取消'
                : '[放置] 移动鼠标选择网格（绿色高亮），左键放置；再次点击按钮取消']);
    }

    // 基准面射线 → 网格坐标（地图外返回 null）
    function groundCell(e) {
        updatePointer(e);
        raycaster.setFromCamera(pointer, camera);
        const hits = raycaster.intersectObjects([ground], false);
        if (hits.length === 0) { return null; }
        const gx = Math.floor(hits[0].point.x);
        const gy = Math.floor(hits[0].point.z);
        const w = lastState ? lastState.Width : 30;
        const h = lastState ? lastState.Height : 30;
        if (gx < 0 || gx >= w || gy < 0 || gy >= h) { return null; }
        return { x: gx, y: gy };
    }

    renderer.domElement.addEventListener('pointermove', function (e) {
        if (!placeMode) { return; }
        const cell = groundCell(e);
        if (!cell) { placeHighlight.visible = false; placeBorder.visible = false; return; }
        placeHighlight.position.set(cell.x + 0.5, 0.025, cell.y + 0.5);
        placeBorder.position.set(cell.x + 0.5, 0.026, cell.y + 0.5);
        placeHighlight.visible = true;
        placeBorder.visible = true;
    });

    document.getElementById('btn-cust-add').addEventListener('click', function () {
        if (placeMode === 'cust') { exitPlaceMode(); return; }
        const radius = vali('mg-cr') || 5, stall = vali('mg-cs') || 1;
        if (isNaN(radius) || radius < 1 || isNaN(stall) || stall < 1) { appendLog(['[错误] 半径/停滞需为 >=1 的整数']); return; }
        if (pendingVector.length === 0) { appendLog(['[错误] 至少添加一条倾向']); return; }
        if (placeMode) { exitPlaceMode(); }
        enterPlaceMode('cust');
    });

    document.getElementById('btn-gen-place').addEventListener('click', function () {
        if (placeMode === 'gen') { exitPlaceMode(); return; }
        if (!val('mg-gen-sel')) { appendLog(['[错误] 先注册并选择产生器']); return; }
        if (placeMode) { exitPlaceMode(); }
        enterPlaceMode('gen');
    });

    document.getElementById('btn-ele-pick').addEventListener('click', function () {
        if (placeMode === 'elem') { exitPlaceMode(); return; }
        if (placeMode) { exitPlaceMode(); }
        enterPlaceMode('elem');
    });

    // 放置/选格模式：提交后保留配置，允许连续操作（同配置多次）
    function placeAtCell(cell) {
        if (placeMode === 'cust') {
            if (placeTarget && placeTarget.kind === 'cust') {
                // 从回收池放回地图：放置一次后自动退出（目标已回地图，列表按钮将消失）
                runCommand('cust place ' + placeTarget.id + ' ' + cell.x + ' ' + cell.y);
                exitPlaceMode();
                return;
            }
            const radius = vali('mg-cr') || 5, stall = vali('mg-cs') || 1;
            const vec = pendingVector.map(function (v) { return v[0] + ':' + v[1]; }).join(',');
            runCommand('cust add ' + cell.x + ' ' + cell.y + ' ' + radius + ' ' + vec + ' stall ' + stall);
        } else if (placeMode === 'gen') {
            // 列表「放置」优先于顶部选择器（未放置产生器回地图）；顶部选择器为常规放置/移动
            const id = (placeTarget && placeTarget.kind === 'gen') ? placeTarget.id : val('mg-gen-sel');
            if (!id) { return; }
            runCommand('gen place ' + id + ' ' + cell.x + ' ' + cell.y);
            if (placeTarget && placeTarget.kind === 'gen') { exitPlaceMode(); }   // 放置后自动退出（已放置）
        } else if (placeMode === 'elem') {
            if (placeTarget && placeTarget.kind === 'elem') {
                // 从池取 1 放置，保持模式可连续（池耗尽服务端拒绝并反馈）
                runCommand('elem place ' + cell.x + ' ' + cell.y + ' ' + placeTarget.id + ' 1');
                return;
            }
            // 选格：填入坐标 → 退出选择模式 → 刷新列表（加载该格元素到可编辑表单）
            document.getElementById('mg-ex').value = cell.x;
            document.getElementById('mg-ey').value = cell.y;
            exitPlaceMode();
            if (lastState) { rebuildMg(lastState); }
            appendLog(['[元素] 已选择地格 (' + cell.x + ', ' + cell.y + ')，列表已加载该格元素，修改自动同步']);
        } else if (placeMode === 'move') {
            // 瞬移：顾客 cust move（保留 Id/外观/默认位置一并更新）；产生器 gen place（覆盖坐标，保留注册/方案）
            const t = moveTarget;
            exitPlaceMode();
            if (!t) { return; }
            if (t.kind === 'customer') {
                runCommand('cust move ' + t.data.Id + ' ' + cell.x + ' ' + cell.y);
            } else {
                runCommand('gen place ' + t.data.Id + ' ' + cell.x + ' ' + cell.y);
            }
        }
    }

    // 产生器规则：注册字典模式（元素名+维度+权重 分框逐条添加，提交时拼接）
    const rulePreview = document.getElementById('rule-preview');
    let pendingRules = [];

    function renderRules() {
        if (pendingRules.length === 0) {
            rulePreview.innerHTML = '<div class="mg-empty">（未添加规则）</div>';
            return;
        }
        rulePreview.innerHTML = pendingRules.map(function (r, i) {
            return '<div class="mg-item"><span class="mg-txt">' + esc(r[0]) + '→' + esc(r[1]) + '×' + r[2]
                + '</span><button class="mg-del" data-i="' + i + '" title="移除">×</button></div>';
        }).join('');
        const dels = rulePreview.querySelectorAll('.mg-del');
        for (let i = 0; i < dels.length; i++) {
            dels[i].addEventListener('click', function () {
                pendingRules.splice(parseInt(dels[i].getAttribute('data-i'), 10), 1);
                renderRules();
            });
        }
    }

    document.getElementById('btn-rule-add').addEventListener('click', function () {
        const el = val('mg-gel'), dim = val('mg-gdim'), w = vali('mg-gw');
        if (!el || !dim || isNaN(w)) { appendLog(['[错误] 规则需填写元素名/维度/权重']); return; }
        pendingRules.push([el, dim, w]);
        document.getElementById('mg-gel').value = '';
        document.getElementById('mg-gw').value = '';
        renderRules();
    });

    document.getElementById('btn-gen-add').addEventListener('click', function () {
        const id = val('mg-gid'), range = vali('mg-gr');
        if (!id || isNaN(range)) { appendLog(['[错误] 产生器注册需填写 id/range']); return; }
        if (pendingRules.length === 0) { appendLog(['[错误] 至少添加一条规则']); return; }
        const rules = pendingRules.map(function (r) { return r[0] + ':' + r[1] + ':' + r[2]; }).join(',');
        runCommand('gen add ' + id + ' ' + range + ' ' + rules);
        pendingRules = [];
        renderRules();
    });

    document.getElementById('btn-gen-range').addEventListener('click', function () {
        const id = val('mg-gen-sel'), range = vali('mg-grange');
        if (!id || isNaN(range)) { appendLog(['[错误] 改范围需选择产生器并填写新 range']); return; }
        runCommand('gen range ' + id + ' ' + range);
    });

    // 地格元素：先选格（选择模式）→ 列表加载该格元素 → 改数量/改名/新增均自动同步（set 命令，0 = 移除）
    document.getElementById('btn-ele-add').addEventListener('click', function () {
        const x = vali('mg-ex'), y = vali('mg-ey');
        const name = val('mg-ee');
        const q = vali('mg-eq');
        if (x === null || isNaN(x) || x < 0 || x > 29 || y === null || isNaN(y) || y < 0 || y > 29) {
            appendLog(['[错误] 先选择地格（点「选择格子」或输入 X/Y 0-29）']); return;
        }
        if (!name) { appendLog(['[错误] 元素名不能为空']); return; }
        if (q === null || isNaN(q) || q < 1) { appendLog(['[错误] 数量需为 >= 1 的整数']); return; }
        runCommand('set ' + x + ' ' + y + ' ' + name + ' ' + q);   // 自动同步：命令后列表随快照刷新
    });

    // 库存调整：数量可输负数（负数 = 减少剩余库存，不足拒绝）；游玩模式按钮置灰（服务端同时拦截）
    document.getElementById('btn-inv-apply').addEventListener('click', function () {
        const name = val('inv-name');
        const q = vali('inv-qty');
        if (!name) { appendLog(['[错误] 请输入元素名']); return; }
        if (q === null || isNaN(q) || q === 0) { appendLog(['[错误] 数量需为非零整数（负数 = 减少库存）']); return; }
        runCommand('inventory add ' + name + ' ' + q);
        document.getElementById('inv-qty').value = '';
    });

    // 产生器方案：触发/影响/收益 注册字典模式（维度+条件/效果、收益名+数值 分框逐条添加，提交时拼接）
    let pendingTrigger = [];
    let pendingEffect = [];
    let pendingReward = [];

    function renderSchemePreview(el, arr) {
        if (arr.length === 0) {
            el.innerHTML = '<div class="mg-empty">（空）</div>';
            return;
        }
        el.innerHTML = arr.map(function (v, i) {
            return '<div class="mg-item"><span class="mg-txt">' + esc(v[0]) + ':' + esc(v[1])
                + '</span><button class="mg-del" data-i="' + i + '" title="移除">×</button></div>';
        }).join('');
        const dels = el.querySelectorAll('.mg-del');
        for (let i = 0; i < dels.length; i++) {
            dels[i].addEventListener('click', function () {
                arr.splice(parseInt(dels[i].getAttribute('data-i'), 10), 1);
                renderSchemePreview(el, arr);
            });
        }
    }

    const thPreview = document.getElementById('th-preview');
    const efPreview = document.getElementById('ef-preview');
    const rwPreview = document.getElementById('rw-preview');
    renderSchemePreview(thPreview, pendingTrigger);
    renderSchemePreview(efPreview, pendingEffect);
    renderSchemePreview(rwPreview, pendingReward);

    document.getElementById('btn-th-add').addEventListener('click', function () {
        const dim = val('mg-th-dim'), v = val('mg-th-val');
        if (!dim || !v) { appendLog(['[错误] 触发需填写维度/条件']); return; }
        pendingTrigger.push([dim, v]);
        document.getElementById('mg-th-dim').value = '';
        document.getElementById('mg-th-val').value = '';
        renderSchemePreview(thPreview, pendingTrigger);
    });

    document.getElementById('btn-ef-add').addEventListener('click', function () {
        const dim = val('mg-ef-dim'), v = val('mg-ef-val');
        if (!dim || !v) { appendLog(['[错误] 影响需填写维度/效果']); return; }
        pendingEffect.push([dim, v]);
        document.getElementById('mg-ef-dim').value = '';
        document.getElementById('mg-ef-val').value = '';
        renderSchemePreview(efPreview, pendingEffect);
    });

    document.getElementById('btn-rw-add').addEventListener('click', function () {
        const name = val('mg-rw-name'), v = val('mg-rw-val');
        const nv = parseFloat(v);
        if (!name) { appendLog(['[错误] 收益需填写收益名（如 turnover）']); return; }
        if (v === '' || isNaN(nv) || nv < 0) { appendLog(['[错误] 收益数值需为 >= 0 的数字']); return; }
        pendingReward.push([name, nv]);
        document.getElementById('mg-rw-name').value = '';
        document.getElementById('mg-rw-val').value = '';
        renderSchemePreview(rwPreview, pendingReward);
    });

    document.getElementById('btn-gen-scheme').addEventListener('click', function () {
        const id = val('mg-gen-sel'), d = vali('mg-gh2') || 1;
        if (!id) { appendLog(['[错误] 先选择产生器']); return; }
        if (pendingTrigger.length === 0 || pendingEffect.length === 0) { appendLog(['[错误] 触发与影响至少各添加一条']); return; }
        const t = pendingTrigger.map(function (v) { return v[0] + ':' + v[1]; }).join(',');
        const e = pendingEffect.map(function (v) { return v[0] + ':' + v[1]; }).join(',');
        const r = pendingReward.map(function (v) { return v[0] + ':' + v[1]; }).join(',');
        const sid = val('mg-scheme-id').trim();   // 方案 id 可选：留空由内核自动生成 S1/S2…
        runCommand('gen scheme ' + id + ' ' + t + ' ' + e + ' ' + d + (r ? ' ' + r : '') + (sid ? ' ' + sid : ''));
        pendingTrigger = [];
        pendingEffect = [];
        pendingReward = [];
        document.getElementById('mg-scheme-id').value = '';
        renderSchemePreview(thPreview, pendingTrigger);
        renderSchemePreview(efPreview, pendingEffect);
        renderSchemePreview(rwPreview, pendingReward);
    });

    // ==================== 播放（单元 7）：定时器每秒推帧 + 恒加速度移动动画 ====================
    let playTimer = null;
    let playing = false;
    const playBtn = document.getElementById('btn-play');

    function pushFrame() {
        fetch('/api/frame', { method: 'POST' })
            .then(function (r) { return r.json(); })
            .then(function (s) {
                if (!s.Success) { appendLog(['[错误] ' + (s.Message || '推帧失败')]); stopPlay(); return; }
                appendLog(s.LogLines || []);
                applyState(s, 'frame');
                rebuildMg(s);
            })
            .catch(function (e) { appendLog(['[错误] 推帧请求失败 ' + e.message]); stopPlay(); });
    }

    function startPlay() {
        if (playing) { return; }
        playing = true;
        playBtn.textContent = '暂停';
        playBtn.classList.add('placing');
        pushFrame();                       // 立即推首帧，再进入每秒节奏
        playTimer = setInterval(pushFrame, 1000);
    }

    function stopPlay() {
        playing = false;
        if (playTimer) { clearInterval(playTimer); playTimer = null; }
        playBtn.textContent = '播放';
        playBtn.classList.remove('placing');
    }

    playBtn.addEventListener('click', function () {
        if (playing) { stopPlay(); } else { startPlay(); }
    });

    // ==================== 交互标签（右上角 toast 列） ====================
    // 新交互触发帧弹签提示，2 秒后自动关闭；新签追加列尾，关闭后下方标签随 flex 上移（+ transition 平滑）
    const toastStack = document.getElementById('toast-stack');
    function showInteractionToast(text) {
        const el = document.createElement('div');
        el.className = 'toast';
        el.textContent = text;
        toastStack.appendChild(el);
        requestAnimationFrame(function () { el.classList.add('show'); });
        setTimeout(function () {
            el.classList.add('closing');
            setTimeout(function () { el.remove(); }, 200);
        }, 2000);
    }
    // 检测新交互开始（对比上一帧快照）：顾客从无交互 → 有交互即为触发帧
    function detectNewInteractions(prev, cur) {
        if (!prev) { return; }   // 首帧/重连不弹历史交互
        const map = {};
        for (let i = 0; i < prev.Customers.length; i++) { map[prev.Customers[i].Id] = prev.Customers[i]; }
        for (let i = 0; i < cur.Customers.length; i++) {
            const c = cur.Customers[i];
            const p = map[c.Id];
            if (c.InteractionId && (!p || !p.InteractionId)) {
                const sid = c.InteractionSchemeId || ('方案[' + ((c.InteractionSchemeIndex || 0) + 1) + ']');
                showInteractionToast('顾客 ' + c.Id + ' 正在 ' + c.InteractionId + ' 处触发 ' + sid);
            }
        }
    }

    // 快照应用到场景：状态栏 + 热力层（维度变化则重建）+ 实体层 + 倒计时
    // mode='frame'（播放推帧）→ 实体差量同步 + 移动动画 + 轨迹线；否则全量重建（命令/初始）
    function applyState(s, mode) {
        // 地图尺寸变化（mapsize / 加载不同尺寸关卡）：重建地面/格线/边界/元素层，热力层几何失效销毁重建
        if (!lastState || lastState.Width !== s.Width || lastState.Height !== s.Height) {
            mapW = s.Width;
            mapH = s.Height;
            rebuildMapBase();
            destroyHeatLayers();
        }
        buildStatusBar(s);
        updateTurnoverBadge(s);
        updateElementLayer(s);
        if (mode === 'frame') {
            syncEntities(s);
            updateMoveLines(s.Moves || []);
        } else {
            buildEntities(s);
            updateMoveLines([]);
        }
        detectNewInteractions(lastState, s);   // 先对比旧帧快照弹签，再更新缓存
        lastState = s;
        updateCountdownTimers(s);
        if (heatLayers.length === 0) { buildHeatUI(s); return; }
        // 维度集合变化（reset 后内核配置变更）→ 移除旧层并重建
        const same = s.Dimensions.length === heatLayers.length &&
            heatLayers.every(function (l, i) { return l.dim === s.Dimensions[i]; });
        if (!same) {
            destroyHeatLayers();
            buildHeatUI(s);
        } else {
            // 维度不变：仅刷新层数据与标注
            for (let i = 0; i < heatLayers.length; i++) {
                const l = heatLayers[i];
                l.conv = s.Conv[l.dim];
                l.raw = s.Raw[l.dim];
                repaintHeatLayer(l);
            }
        }
    }

    function loadState() {
        fetch('/api/state')
            .then(function (r) { return r.json(); })
            .then(function (s) {
                if (!s.Success) { throw new Error(s.Message || '后端返回失败'); }
                applyState(s);
                rebuildMg(s);
            })
            .catch(function (e) {
                statusEl.textContent = '';
                var err = document.createElement('span');
                err.className = 'err';
                err.textContent = '● 连接失败 ' + e.message;
                statusEl.appendChild(err);
            });
    }

    // ==================== 渲染循环 ====================
    function animate() {
        requestAnimationFrame(animate);
        controls.update();
        updateEntityAnimations();                                  // 恒加速度移动动画（0.2s）
        if (lastState) { updateCountdownTimers(lastState); }       // 相机移动时倒计时浮层跟随
        renderer.render(scene, camera);
    }

    onResize();
    loadState();
    animate();
})();
