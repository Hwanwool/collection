using MathNet.Numerics.LinearAlgebra;
using System;
using System.Collections.Generic;
using AtmosphereKernel.Core.Expression;
using AtmosphereKernel.Core.Matrix;
using AtmosphereKernel.Core.Models;

namespace AtmosphereKernel.Core
{
    /// <summary>
    /// 酒馆地块氛围与顾客倾向内核主类。
    /// 事务式帧模型：帧内所有修改进入待定队列，EnterNextFrame 统一提交并推进一帧；
    /// 帧流程：提交变更（回调持久化钩子）→ 产生器氛围计算 → 逐层卷积 → 中断，等待下一轮调用。
    /// </summary>
    public class AtmosphereKernelCore
    {
        private int _width;
        private int _height;
        private Dictionary<string, int>[,] _cells;
        private readonly Dictionary<string, GeneratorConfig> _generators = new Dictionary<string, GeneratorConfig>();
        private readonly Dictionary<string, int[]> _generatorPositions = new Dictionary<string, int[]>();
        private readonly Dictionary<string, Matrix<double>> _dimensions = new Dictionary<string, Matrix<double>>();
        private readonly List<string> _dimensionOrder = new List<string>();
        private readonly List<ChangeRecord> _pendingChanges = new List<ChangeRecord>();
        /// <summary>待定变更队列是否有未提交条目（命令执行后网页端据此触发 EnterNextFrame 提交）。</summary>
        public bool HasPendingChanges { get { return _pendingChanges.Count > 0; } }
        private readonly Random _random = new Random();

        private Dictionary<string, float[,]> _rawMap;
        private Dictionary<string, float[,]> _convolvedMap;
        private bool _hasFrameResult;

        /// <summary>帧提交回调（用于写入持久化日志），由持久化层接入。</summary>
        public Action<List<ChangeRecord>> OnFrameCommitted { get; set; }

        public int Width { get { return _width; } }
        public int Height { get { return _height; } }

        public AtmosphereKernelCore(int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                throw new ArgumentException("地图尺寸必须为正数。");
            }
            _width = width;
            _height = height;
            _cells = new Dictionary<string, int>[width, height];
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    _cells[x, y] = new Dictionary<string, int>();
                }
            }
        }

        // ==================== API-8：地图尺寸 ====================

        /// <summary>修改地图尺寸：重建格子数组，板上元素全部清空、产生器位置全部清除（注册保留，供重新放置）、待定变更一并清空；维度与卷积核保留。</summary>
        public KernelResult ResizeMap(int width, int height)
        {
            if (width <= 0 || height <= 0) { return KernelResult.Fail("地图尺寸必须为正数"); }
            _width = width;
            _height = height;
            _cells = new Dictionary<string, int>[width, height];
            for (int x = 0; x < width; x++)
            {
                for (int y = 0; y < height; y++)
                {
                    _cells[x, y] = new Dictionary<string, int>();
                }
            }
            _generatorPositions.Clear();
            _pendingChanges.Clear();
            ComputeAtmosphereMaps();   // 尺寸变更后重新生成空氛围图（快照/推帧立即可用，不触发"尚未生成氛围图"）
            return KernelResult.Ok("地图已调整为 " + width + "×" + height + "（元素清空、产生器位置清除，待重新放置）");
        }

        // ==================== API-1：地格元素（事务式） ====================

        public KernelResult AddElement(int x, int y, string element, int count)
        {
            if (!InBounds(x, y)) { return KernelResult.Fail("坐标越界: (" + x + "," + y + ")"); }
            if (string.IsNullOrEmpty(element)) { return KernelResult.Fail("元素类型不能为空"); }
            if (count <= 0) { return KernelResult.Fail("数量必须为正数"); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.AddElement, X = x, Y = y, Key = element, Value = count });
            return KernelResult.Ok("已入队: (" + x + "," + y + ") " + element + " x" + count);
        }

        public KernelResult RemoveElement(int x, int y, string element, int count)
        {
            if (!InBounds(x, y)) { return KernelResult.Fail("坐标越界: (" + x + "," + y + ")"); }
            if (string.IsNullOrEmpty(element)) { return KernelResult.Fail("元素类型不能为空"); }
            if (count <= 0) { return KernelResult.Fail("数量必须为正数"); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.RemoveElement, X = x, Y = y, Key = element, Value = count });
            return KernelResult.Ok("已入队: (" + x + "," + y + ") " + element + " -" + count);
        }

        public KernelResult SetElement(int x, int y, string element, int count)
        {
            if (!InBounds(x, y)) { return KernelResult.Fail("坐标越界: (" + x + "," + y + ")"); }
            if (string.IsNullOrEmpty(element)) { return KernelResult.Fail("元素类型不能为空"); }
            if (count < 0) { return KernelResult.Fail("数量不能为负数"); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.SetElement, X = x, Y = y, Key = element, Value = count });
            return KernelResult.Ok("已入队: (" + x + "," + y + ") " + element + " =" + count);
        }

        /// <summary>查询已提交状态中该格该元素的数量（0 表示不存在）。</summary>
        public KernelResult<int> GetElementCount(int x, int y, string element)
        {
            if (!InBounds(x, y)) { return KernelResult<int>.Fail("坐标越界: (" + x + "," + y + ")"); }
            if (string.IsNullOrEmpty(element)) { return KernelResult<int>.Fail("元素类型不能为空"); }
            int cnt;
            if (_cells[x, y].TryGetValue(element, out cnt))
            {
                return KernelResult<int>.Ok(cnt);
            }
            return KernelResult<int>.Ok(0);
        }

        // ==================== API-2：产生器（事务式） ====================

        public KernelResult RegisterGenerator(GeneratorConfig config)
        {
            if (config == null) { return KernelResult.Fail("产生器配置不能为空"); }
            if (string.IsNullOrEmpty(config.Id)) { return KernelResult.Fail("产生器 id 不能为空"); }
            if (config.Range < 1) { return KernelResult.Fail("产生器范围必须 >= 1"); }
            if (config.Rules == null || config.Rules.Count == 0) { return KernelResult.Fail("产生器规则不能为空"); }
            if (IsGeneratorRegistered(config.Id)) { return KernelResult.Fail("产生器已注册: " + config.Id); }
            foreach (GeneratorRule rule in config.Rules)
            {
                if (string.IsNullOrEmpty(rule.Element)) { return KernelResult.Fail("规则元素不能为空"); }
                if (!IsDimensionRegistered(rule.Dimension))
                {
                    return KernelResult.Fail("规则引用了未注册的维度: " + rule.Dimension + "（不自动扩展维度）");
                }
            }
            string schemeError = ValidateInteractions(config);
            if (schemeError != null) { return KernelResult.Fail(schemeError); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.RegisterGenerator, Key = config.Id, Config = CloneConfig(config) });
            return KernelResult.Ok("已入队: " + config.Id);
        }

        public KernelResult PlaceGenerator(string id, int x, int y)
        {
            if (!IsGeneratorRegistered(id)) { return KernelResult.Fail("产生器未注册: " + id); }
            if (!InBounds(x, y)) { return KernelResult.Fail("坐标越界: (" + x + "," + y + ")"); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.PlaceGenerator, Key = id, X = x, Y = y });
            return KernelResult.Ok("已入队: " + id + " → (" + x + "," + y + ")");
        }

        public KernelResult RemoveGenerator(string id)
        {
            if (!IsGeneratorRegistered(id)) { return KernelResult.Fail("产生器未注册: " + id); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.RemoveGenerator, Key = id });
            return KernelResult.Ok("已入队: " + id);
        }

        /// <summary>取消产生器放置：仅清除放置位置（保留注册，供重新放置），区别于 RemoveGenerator 的完全注销。</summary>
        public KernelResult UnplaceGenerator(string id)
        {
            if (!IsGeneratorRegistered(id)) { return KernelResult.Fail("产生器未注册: " + id); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.UnplaceGenerator, Key = id });
            return KernelResult.Ok("已入队: " + id + "（取消放置，保留注册）");
        }

        public KernelResult SetGeneratorRange(string id, int range)
        {
            if (!IsGeneratorRegistered(id)) { return KernelResult.Fail("产生器未注册: " + id); }
            if (range < 1) { return KernelResult.Fail("产生器范围必须 >= 1"); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.SetGeneratorRange, Key = id, Value = range });
            return KernelResult.Ok("已入队: " + id + " range=" + range);
        }

        /// <summary>查询全部已提交生效的产生器。</summary>
        public KernelResult<List<GeneratorConfig>> GetAllGenerators()
        {
            var list = new List<GeneratorConfig>();
            foreach (GeneratorConfig g in _generators.Values)
            {
                list.Add(CloneConfig(g));
            }
            return KernelResult<List<GeneratorConfig>>.Ok(list);
        }

        /// <summary>查询单个已提交生效的产生器。</summary>
        public KernelResult<GeneratorConfig> GetGenerator(string id)
        {
            GeneratorConfig g;
            if (_generators.TryGetValue(id, out g))
            {
                return KernelResult<GeneratorConfig>.Ok(CloneConfig(g));
            }
            return KernelResult<GeneratorConfig>.Fail("产生器未注册: " + id);
        }

        /// <summary>查询已提交生效产生器的放置坐标；未放置（或待定未提交）返回错误。</summary>
        public KernelResult<int[]> GetGeneratorPosition(string id)
        {
            int[] pos;
            if (_generatorPositions.TryGetValue(id, out pos))
            {
                return KernelResult<int[]>.Ok(new int[] { pos[0], pos[1] });
            }
            return KernelResult<int[]>.Fail("产生器未放置: " + id);
        }

        /// <summary>
        /// 为已注册产生器追加交互方案（事务式）：帧提交时写入 config.json（读-改-写按 id 追加方案），
        /// 不写 log、不参与重放；方案顺序即判定优先级（判定器自上到下取首个满足）。
        /// 产生器可为本帧待定注册（gen add 未提交时允许同步定义方案，ApplyChange 按入队顺序先注册后追加）。
        /// </summary>
        public KernelResult AddInteractionScheme(string id, InteractionScheme scheme)
        {
            if (string.IsNullOrEmpty(id)) { return KernelResult.Fail("产生器 id 不能为空"); }
            if (!IsGeneratorRegistered(id)) { return KernelResult.Fail("产生器未注册: " + id); }
            if (scheme == null) { return KernelResult.Fail("交互方案不能为空"); }
            var probe = new GeneratorConfig { Id = id };
            probe.Interactions.Add(scheme);
            string schemeError = ValidateInteractions(probe);
            if (schemeError != null) { return KernelResult.Fail(schemeError); }
            // 方案序号 = 已提交方案数 + 本帧待定注册携带的方案数 + 本帧已入队的方案数（先计数后入队，不含自身）
            int count = 0;
            GeneratorConfig g;
            if (_generators.TryGetValue(id, out g)) { count += g.Interactions.Count; }
            foreach (ChangeRecord c in _pendingChanges)
            {
                if (c.Type == ChangeType.RegisterGenerator && c.Key == id && c.Config != null)
                {
                    count += c.Config.Interactions.Count;
                }
                else if (c.Type == ChangeType.AddInteractionScheme && c.Key == id)
                {
                    count++;
                }
            }
            // 方案 id 未指定时自动生成：与方案序号一致（S1/S2…），保证未命名方案也有稳定标识（前端标签展示/关卡持久化）
            if (string.IsNullOrEmpty(scheme.Id))
            {
                scheme.Id = "S" + (count + 1);
            }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.AddInteractionScheme, Key = id, Scheme = CloneScheme(scheme) });
            return KernelResult.Ok("已入队: " + id + " 方案[" + (count + 1) + "]");
        }

        /// <summary>为缺少 id 的交互方案按序号补齐（旧数据兼容）：方案顺序即 id 序号（S1/S2…）。</summary>
        public static void EnsureSchemeIds(List<GeneratorConfig> generators)
        {
            if (generators == null) { return; }
            foreach (GeneratorConfig g in generators)
            {
                if (g == null || g.Interactions == null) { continue; }
                for (int i = 0; i < g.Interactions.Count; i++)
                {
                    if (g.Interactions[i] != null && string.IsNullOrEmpty(g.Interactions[i].Id))
                    {
                        g.Interactions[i].Id = "S" + (i + 1);
                    }
                }
            }
        }

        // ==================== API-6：维度与卷积核 ====================

        /// <summary>注册维度，kernel 为行优先扁平数组；null 时使用默认 3×3 全 1 核。</summary>
        public KernelResult AddDimension(string name, double[] kernel = null)
        {
            if (string.IsNullOrEmpty(name)) { return KernelResult.Fail("维度名称不能为空"); }
            if (IsDimensionRegistered(name)) { return KernelResult.Fail("维度已注册: " + name); }
            if (kernel != null)
            {
                try { MatrixOps.KernelFromArray(kernel); }
                catch (ArgumentException e) { return KernelResult.Fail(e.Message); }
            }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.AddDimension, Key = name, Kernel = kernel });
            return KernelResult.Ok("已入队: " + name);
        }

        public KernelResult SetKernel(string name, double[] kernel)
        {
            if (!_dimensions.ContainsKey(name)) { return KernelResult.Fail("维度未注册: " + name); }
            if (kernel == null) { return KernelResult.Fail("卷积核不能为空"); }
            try { MatrixOps.KernelFromArray(kernel); }
            catch (ArgumentException e) { return KernelResult.Fail(e.Message); }
            _pendingChanges.Add(new ChangeRecord { Type = ChangeType.SetKernel, Key = name, Kernel = kernel });
            return KernelResult.Ok("已入队: " + name);
        }

        /// <summary>读取指定维度的卷积核（行优先扁平数组，如 3×3 核为 9 长度；未注册维度返回错误）——关卡保存用。</summary>
        public KernelResult<double[]> GetKernel(string name)
        {
            Matrix<double> kernel;
            if (!_dimensions.TryGetValue(name, out kernel)) { return KernelResult<double[]>.Fail("维度未注册: " + name); }
            return KernelResult<double[]>.Ok(kernel.ToRowMajorArray());
        }

        // ==================== API-3：顾客移动目标（只读，不推进帧） ====================

        /// <summary>
        /// 计算顾客移动目标：顾客向量 R 与搜索半径内（以当前格为中心的方形区域）各格
        /// 卷积氛围向量 E 做点积（Σ Eᵢ×Rᵢ），取点积最大格为移动目标；多个最大时随机取一。
        /// 顾客向量缺失维度补 0；含未注册维度键 → 返回错误；负值维度惩罚对应氛围。
        /// </summary>
        public KernelResult<MoveTarget> ComputeMoveTarget(int x, int y, int radius, Dictionary<string, float> vector)
        {
            if (!_hasFrameResult) { return KernelResult<MoveTarget>.Fail("尚未生成氛围图，请先调用 EnterNextFrame"); }
            if (!InBounds(x, y)) { return KernelResult<MoveTarget>.Fail("坐标越界: (" + x + "," + y + ")"); }
            if (radius < 1) { return KernelResult<MoveTarget>.Fail("搜索半径必须 >= 1"); }
            if (_dimensions.Count == 0) { return KernelResult<MoveTarget>.Fail("尚未注册任何维度，无法计算顾客倾向"); }

            var vecResult = BuildCustomerVector(vector);
            if (!vecResult.Success) { return KernelResult<MoveTarget>.Fail(vecResult.Message); }
            double[] r = vecResult.Data.Array;

            // 倾向矩阵（全图点积）是移动目标判断的唯一依据，保证两者数值完全一致
            double[,] tendency = ComputeTendencyMap(r);
            double best = double.NegativeInfinity;
            var candidates = new List<int[]>();
            for (int dx = -radius; dx <= radius; dx++)
            {
                for (int dy = -radius; dy <= radius; dy++)
                {
                    int cx = x + dx;
                    int cy = y + dy;
                    if (!InBounds(cx, cy)) { continue; }
                    double score = tendency[cx, cy];
                    if (score > best + 1e-9)
                    {
                        best = score;
                        candidates.Clear();
                        candidates.Add(new int[] { cx, cy });
                    }
                    else if (Math.Abs(score - best) <= 1e-9)
                    {
                        candidates.Add(new int[] { cx, cy });
                    }
                }
            }

            int[] pick = candidates[_random.Next(candidates.Count)];
            return KernelResult<MoveTarget>.Ok(new MoveTarget { X = pick[0], Y = pick[1], Score = best });
        }

        /// <summary>
        /// 顾客倾向图（只读，不推进帧）：全图每格 = 卷积氛围向量 E 与顾客向量 R 的点积值，
        /// 与 ComputeMoveTarget 的移动目标判断使用同一倾向矩阵。
        /// </summary>
        public KernelResult<float[,]> GetTendencyMap(Dictionary<string, float> vector)
        {
            if (!_hasFrameResult) { return KernelResult<float[,]>.Fail("尚未生成氛围图，请先调用 EnterNextFrame"); }
            if (_dimensions.Count == 0) { return KernelResult<float[,]>.Fail("尚未注册任何维度，无法计算顾客倾向"); }
            var vecResult = BuildCustomerVector(vector);
            if (!vecResult.Success) { return KernelResult<float[,]>.Fail(vecResult.Message); }

            double[,] map = ComputeTendencyMap(vecResult.Data.Array);
            var fmap = new float[_width, _height];
            for (int x = 0; x < _width; x++)
            {
                for (int y = 0; y < _height; y++)
                {
                    fmap[x, y] = (float)map[x, y];
                }
            }
            return KernelResult<float[,]>.Ok(fmap);
        }

        /// <summary>全图倾向矩阵：每格 = 卷积氛围向量 E 与顾客向量 R 的点积（double 精度）。</summary>
        private double[,] ComputeTendencyMap(double[] r)
        {
            var map = new double[_width, _height];
            for (int x = 0; x < _width; x++)
            {
                for (int y = 0; y < _height; y++)
                {
                    double score = 0.0;
                    for (int i = 0; i < _dimensionOrder.Count; i++)
                    {
                        score += _convolvedMap[_dimensionOrder[i]][x, y] * r[i];
                    }
                    map[x, y] = score;
                }
            }
            return map;
        }

        /// <summary>顾客向量字典 → 内部数组：校验未注册维度键，缺失维度补 0。</summary>
        private KernelResult<CustomerVector> BuildCustomerVector(Dictionary<string, float> vector)
        {
            if (vector == null) { return KernelResult<CustomerVector>.Fail("顾客向量不能为空"); }
            foreach (string key in vector.Keys)
            {
                if (!_dimensions.ContainsKey(key))
                {
                    return KernelResult<CustomerVector>.Fail("顾客向量包含未注册维度: " + key);
                }
            }
            var arr = new double[_dimensionOrder.Count];
            for (int i = 0; i < _dimensionOrder.Count; i++)
            {
                float v;
                if (vector.TryGetValue(_dimensionOrder[i], out v))
                {
                    arr[i] = v;
                }
            }
            return KernelResult<CustomerVector>.Ok(new CustomerVector(arr));
        }

        // ==================== API-7：待定变更查询 ====================

        /// <summary>返回当前帧内全部待定变更（快照拷贝）。</summary>
        public List<ChangeRecord> GetPendingChanges()
        {
            return new List<ChangeRecord>(_pendingChanges);
        }

        // ==================== API-8：交互表达式求值 ====================

        /// <summary>
        /// 求值交互表达式（trigger/effect 用）：expr 支持数值/维度名/四则运算/括号，
        /// 维度名以 vector 中该维度的当前值代入。仅求值，不修改任何状态。
        /// </summary>
        public KernelResult<double> EvaluateExpression(string expr, Dictionary<string, float> vector)
        {
            if (string.IsNullOrWhiteSpace(expr)) { return KernelResult<double>.Fail("表达式不能为空"); }
            if (vector == null) { return KernelResult<double>.Fail("顾客向量不能为空"); }
            foreach (string key in vector.Keys)
            {
                if (!_dimensions.ContainsKey(key))
                {
                    return KernelResult<double>.Fail("顾客向量包含未注册维度: " + key);
                }
            }
            var variables = new Dictionary<string, double>();
            foreach (var kv in vector) { variables[kv.Key] = kv.Value; }
            try
            {
                return KernelResult<double>.Ok(ExpressionEvaluator.Evaluate(expr, variables));
            }
            catch (FormatException e)
            {
                return KernelResult<double>.Fail(e.Message);
            }
        }

        // ==================== 交互方案校验 ====================

        private static readonly string[] InteractionOperators = { ">=", "<=", "!=", ">", "<", "=" };

        /// <summary>从触发值中分离操作符（取首个匹配前缀）；无合法操作符返回 null。</summary>
        private static string TrySplitOperator(string text)
        {
            if (string.IsNullOrEmpty(text)) { return null; }
            foreach (string op in InteractionOperators)
            {
                if (text.StartsWith(op)) { return op; }
            }
            return null;
        }

        /// <summary>
        /// 校验产生器交互方案：维度已注册、触发操作符合法、表达式语法正确（ExpressionEvaluator.Validate）、
        /// 交互时间 >= 1 帧、收益名非空且数值 >= 0；返回错误信息，null 表示通过。
        /// </summary>
        private string ValidateInteractions(GeneratorConfig config)
        {
            if (config.Interactions == null || config.Interactions.Count == 0) { return null; }
            var knownNames = new HashSet<string>(_dimensions.Keys);
            for (int i = 0; i < config.Interactions.Count; i++)
            {
                InteractionScheme sch = config.Interactions[i];
                string where = config.Id + " 方案[" + (i + 1) + "]";
                if (sch == null) { return where + " 为空"; }
                if (sch.Duration < 1) { return where + " 交互时间必须 >= 1 帧（当前 " + sch.Duration + "）"; }
                if (sch.Trigger == null || sch.Trigger.Count == 0) { return where + " 触发规则不能为空"; }
                if (sch.Effect == null || sch.Effect.Count == 0) { return where + " 交互影响不能为空"; }
                foreach (var kv in sch.Trigger)
                {
                    if (!_dimensions.ContainsKey(kv.Key)) { return where + " 触发维度未注册: " + kv.Key; }
                    string op = TrySplitOperator(kv.Value);
                    if (op == null) { return where + " 触发值缺少合法操作符(> >= < <= = !=): " + kv.Value; }
                    try { ExpressionEvaluator.Validate(kv.Value.Substring(op.Length), knownNames); }
                    catch (FormatException e) { return where + " 触发表达式非法: " + e.Message; }
                }
                foreach (var kv in sch.Effect)
                {
                    if (!_dimensions.ContainsKey(kv.Key)) { return where + " 影响维度未注册: " + kv.Key; }
                    string expr = kv.Value;
                    if (expr.Length > 0 && (expr[0] == '+' || expr[0] == '-')) { expr = expr.Substring(1); }
                    try { ExpressionEvaluator.Validate(expr, knownNames); }
                    catch (FormatException e) { return where + " 影响表达式非法: " + e.Message; }
                }
                if (sch.Reward != null)
                {
                    foreach (var kv in sch.Reward)
                    {
                        if (string.IsNullOrEmpty(kv.Key)) { return where + " 收益名不能为空"; }
                        if (double.IsNaN(kv.Value) || kv.Value < 0) { return where + " 收益数值必须 >= 0（" + kv.Key + "=" + kv.Value + "）"; }
                    }
                }
            }
            return null;
        }

        // ==================== 启动恢复（持久化层使用） ====================

        /// <summary>
        /// 初始配置直接注册（config.json）：维度（默认 3×3 全 1 核）与产生器，
        /// 不入待定队列、不触发日志回调；产生器规则引用未注册维度 → 返回错误。
        /// </summary>
        public KernelResult Bootstrap(KernelConfig config)
        {
            if (config == null) { return KernelResult.Fail("配置不能为空"); }
            if (config.Dimensions == null || config.Dimensions.Count == 0)
            {
                return KernelResult.Fail("config.json 未配置任何初始维度");
            }
            foreach (string dim in config.Dimensions)
            {
                if (string.IsNullOrEmpty(dim)) { return KernelResult.Fail("维度名不能为空"); }
                if (_dimensions.ContainsKey(dim)) { return KernelResult.Fail("config.json 维度重复: " + dim); }
                // 卷积核：config.kernels 含该维度则用其核（关卡恢复），否则默认 3×3 全 1 核
                if (config.Kernels != null && config.Kernels.ContainsKey(dim))
                {
                    try { _dimensions[dim] = MatrixOps.KernelFromArray(config.Kernels[dim]); }
                    catch (ArgumentException e) { return KernelResult.Fail("维度 " + dim + " 卷积核非法: " + e.Message); }
                }
                else
                {
                    _dimensions[dim] = MatrixOps.OnesKernel(3);
                }
                _dimensionOrder.Add(dim);
            }
            if (config.Generators != null)
            {
                foreach (GeneratorConfig g in config.Generators)
                {
                    if (string.IsNullOrEmpty(g.Id)) { return KernelResult.Fail("产生器 id 不能为空"); }
                    if (_generators.ContainsKey(g.Id)) { return KernelResult.Fail("config.json 产生器重复: " + g.Id); }
                    if (g.Range < 1) { return KernelResult.Fail("产生器范围必须 >= 1: " + g.Id); }
                    if (g.Rules == null || g.Rules.Count == 0) { return KernelResult.Fail("产生器规则不能为空: " + g.Id); }
                    foreach (GeneratorRule rule in g.Rules)
                    {
                        if (string.IsNullOrEmpty(rule.Element)) { return KernelResult.Fail("规则元素不能为空: " + g.Id); }
                        if (!_dimensions.ContainsKey(rule.Dimension))
                        {
                            return KernelResult.Fail("产生器 " + g.Id + " 规则引用未注册维度: " + rule.Dimension);
                        }
                    }
                    string schemeError = ValidateInteractions(g);
                    if (schemeError != null) { return KernelResult.Fail(schemeError); }
                    _generators[g.Id] = CloneConfig(g);
                }
            }
            return KernelResult.Ok("初始化 " + _dimensionOrder.Count + " 个维度, " + _generators.Count + " 个产生器");
        }

        /// <summary>
        /// 重放一帧已提交变更（启动恢复 log.jsonl 用）：直接应用，不入待定队列、不触发日志回调。
        /// </summary>
        public KernelResult ReplayFrame(List<ChangeRecord> changes)
        {
            if (changes == null) { return KernelResult.Fail("变更列表不能为空"); }
            foreach (ChangeRecord c in changes)
            {
                if (c == null) { return KernelResult.Fail("变更记录为空"); }
                ApplyChange(c);
            }
            return KernelResult.Ok("重放 " + changes.Count + " 条变更");
        }

        // ==================== API-5：氛围图查询（帧结果） ====================

        /// <summary>全部地格元素快照（key = "x,y"，value = 元素名 → 数量；空格不包含）。</summary>
        public KernelResult<Dictionary<string, Dictionary<string, int>>> GetCellElements()
        {
            var result = new Dictionary<string, Dictionary<string, int>>();
            for (int y = 0; y < _height; y++)
            {
                for (int x = 0; x < _width; x++)
                {
                    if (_cells[x, y].Count > 0)
                    {
                        result[x + "," + y] = new Dictionary<string, int>(_cells[x, y]);
                    }
                }
            }
            return KernelResult<Dictionary<string, Dictionary<string, int>>>.Ok(result);
        }

        public KernelResult<Dictionary<string, float[,]>> GetRawAtmosphereMap()
        {
            if (!_hasFrameResult) { return KernelResult<Dictionary<string, float[,]>>.Fail("尚未生成氛围图，请先调用 EnterNextFrame"); }
            return KernelResult<Dictionary<string, float[,]>>.Ok(CloneMap(_rawMap));
        }

        public KernelResult<Dictionary<string, float[,]>> GetConvolvedAtmosphereMap()
        {
            if (!_hasFrameResult) { return KernelResult<Dictionary<string, float[,]>>.Fail("尚未生成氛围图，请先调用 EnterNextFrame"); }
            return KernelResult<Dictionary<string, float[,]>>.Ok(CloneMap(_convolvedMap));
        }

        // ==================== API-3/4：帧推进 ====================

        /// <summary>
        /// 提交全部待定变更并推进一帧：
        /// 提交变更（触发持久化回调）→ 产生器按方形范围累加氛围点 → 逐维度卷积 → 中断。
        /// </summary>
        public KernelResult EnterNextFrame()
        {
            var committed = new List<ChangeRecord>(_pendingChanges);
            foreach (ChangeRecord c in committed)
            {
                ApplyChange(c);
            }
            if (OnFrameCommitted != null)
            {
                OnFrameCommitted(committed);
            }
            _pendingChanges.Clear();
            ComputeAtmosphereMaps();
            return KernelResult.Ok("提交 " + committed.Count + " 条变更，生成 " + _dimensions.Count + " 个维度氛围图");
        }

        // ==================== 内部实现 ====================

        private bool InBounds(int x, int y)
        {
            return x >= 0 && x < _width && y >= 0 && y < _height;
        }

        /// <summary>产生器 id 是否已注册（含本帧待定队列中的注册）。</summary>
        private bool IsGeneratorRegistered(string id)
        {
            if (_generators.ContainsKey(id)) { return true; }
            foreach (ChangeRecord c in _pendingChanges)
            {
                if (c.Type == ChangeType.RegisterGenerator && c.Key == id) { return true; }
            }
            return false;
        }

        /// <summary>维度是否已注册（含本帧待定队列中的注册）。</summary>
        private bool IsDimensionRegistered(string name)
        {
            if (_dimensions.ContainsKey(name)) { return true; }
            foreach (ChangeRecord c in _pendingChanges)
            {
                if (c.Type == ChangeType.AddDimension && c.Key == name) { return true; }
            }
            return false;
        }

        private void ApplyChange(ChangeRecord c)
        {
            switch (c.Type)
            {
                case ChangeType.AddElement:
                    {
                        var cell = _cells[c.X, c.Y];
                        int old;
                        cell.TryGetValue(c.Key, out old);
                        cell[c.Key] = old + c.Value;
                        break;
                    }
                case ChangeType.RemoveElement:
                    {
                        var cell = _cells[c.X, c.Y];
                        int cur;
                        if (cell.TryGetValue(c.Key, out cur))
                        {
                            int left = cur - c.Value;
                            if (left <= 0) { cell.Remove(c.Key); }
                            else { cell[c.Key] = left; }
                        }
                        break;
                    }
                case ChangeType.SetElement:
                    {
                        var cell = _cells[c.X, c.Y];
                        if (c.Value <= 0) { cell.Remove(c.Key); }
                        else { cell[c.Key] = c.Value; }
                        break;
                    }
                case ChangeType.RegisterGenerator:
                    _generators[c.Key] = CloneConfig(c.Config);
                    break;
                case ChangeType.PlaceGenerator:
                    _generatorPositions[c.Key] = new int[] { c.X, c.Y };
                    break;
                case ChangeType.RemoveGenerator:
                    _generators.Remove(c.Key);
                    _generatorPositions.Remove(c.Key);
                    break;
                case ChangeType.UnplaceGenerator:
                    _generatorPositions.Remove(c.Key);   // 仅清除放置位置，注册保留
                    break;
                case ChangeType.SetGeneratorRange:
                    {
                        GeneratorConfig g;
                        if (_generators.TryGetValue(c.Key, out g)) { g.Range = c.Value; }
                        break;
                    }
                case ChangeType.AddDimension:
                    _dimensions[c.Key] = c.Kernel == null ? MatrixOps.OnesKernel(3) : MatrixOps.KernelFromArray(c.Kernel);
                    _dimensionOrder.Add(c.Key);
                    break;
                case ChangeType.SetKernel:
                    _dimensions[c.Key] = MatrixOps.KernelFromArray(c.Kernel);
                    break;
                case ChangeType.AddInteractionScheme:
                    {
                        GeneratorConfig g;
                        if (_generators.TryGetValue(c.Key, out g) && c.Scheme != null)
                        {
                            g.Interactions.Add(CloneScheme(c.Scheme));
                        }
                        break;
                    }
            }
        }

        /// <summary>遍历已放置的产生器，在方形范围（Chebyshev）内按元素计数×权重累加氛围点，再逐维度卷积。</summary>
        private void ComputeAtmosphereMaps()
        {
            var raw = new Dictionary<string, float[,]>();
            foreach (string dim in _dimensions.Keys)
            {
                raw[dim] = new float[_width, _height];
            }

            foreach (GeneratorConfig g in _generators.Values)
            {
                int[] pos;
                if (!_generatorPositions.TryGetValue(g.Id, out pos)) { continue; }
                int range = g.Range;
                for (int dx = -range; dx <= range; dx++)
                {
                    for (int dy = -range; dy <= range; dy++)
                    {
                        int cx = pos[0] + dx;
                        int cy = pos[1] + dy;
                        if (cx < 0 || cx >= _width || cy < 0 || cy >= _height) { continue; }
                        foreach (GeneratorRule rule in g.Rules)
                        {
                            float[,] map;
                            if (!raw.TryGetValue(rule.Dimension, out map)) { continue; }
                            // 元素名匹配：先精确查找，未命中再忽略大小写（语言环境无关比较），
                            // 容许规则元素与放置元素的大小写偏差（如规则 wine 匹配板上 Wine）
                            int cnt;
                            var cell = _cells[cx, cy];
                            if (!cell.TryGetValue(rule.Element, out cnt) || cnt <= 0)
                            {
                                cnt = 0;
                                foreach (KeyValuePair<string, int> kv in cell)
                                {
                                    if (string.Equals(kv.Key, rule.Element, StringComparison.OrdinalIgnoreCase) && kv.Value > 0)
                                    {
                                        cnt = kv.Value;
                                        break;
                                    }
                                }
                            }
                            if (cnt > 0)
                            {
                                map[cx, cy] = map[cx, cy] + (float)(cnt * rule.Weight);
                            }
                        }
                    }
                }
            }

            var conv = new Dictionary<string, float[,]>();
            foreach (var pair in _dimensions)
            {
                var input = MatrixOps.ToMatrix(raw[pair.Key]);
                var output = MatrixOps.Convolve(input, pair.Value);
                conv[pair.Key] = MatrixOps.ToFloatArray(output);
            }

            _rawMap = raw;
            _convolvedMap = conv;
            _hasFrameResult = true;
        }

        private static Dictionary<string, float[,]> CloneMap(Dictionary<string, float[,]> src)
        {
            var copy = new Dictionary<string, float[,]>();
            foreach (var pair in src)
            {
                copy[pair.Key] = (float[,])pair.Value.Clone();
            }
            return copy;
        }

        private static GeneratorConfig CloneConfig(GeneratorConfig src)
        {
            var clone = new GeneratorConfig { Id = src.Id, Range = src.Range };
            foreach (GeneratorRule r in src.Rules)
            {
                clone.Rules.Add(new GeneratorRule { Element = r.Element, Dimension = r.Dimension, Weight = r.Weight });
            }
            foreach (InteractionScheme s in src.Interactions)
            {
                clone.Interactions.Add(CloneScheme(s));
            }
            return clone;
        }

        private static InteractionScheme CloneScheme(InteractionScheme s)
        {
            if (s == null) { return null; }
            var scheme = new InteractionScheme { Id = s.Id, Duration = s.Duration };
            if (s.Trigger != null)
            {
                foreach (var kv in s.Trigger) { scheme.Trigger[kv.Key] = kv.Value; }
            }
            if (s.Effect != null)
            {
                foreach (var kv in s.Effect) { scheme.Effect[kv.Key] = kv.Value; }
            }
            if (s.Reward != null)
            {
                foreach (var kv in s.Reward) { scheme.Reward[kv.Key] = kv.Value; }
            }
            return scheme;
        }
    }
}
