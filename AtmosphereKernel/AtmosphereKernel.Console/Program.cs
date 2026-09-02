using AtmosphereKernel.Core;
using AtmosphereKernel.Core.Models;
using AtmosphereKernel.Core.Persistence;
using AtmosphereKernel.Console.Models;
using EmbedIO;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;

namespace AtmosphereKernel.Console
{
    /// <summary>
    /// 调试宿主：命令行 REPL。
    /// 启动加载 data/config.json 初始配置 + 重放 data/log.jsonl 变更日志 + 读取 data/customers.json 顾客实体；
    /// 命令调用内核全部 API，帧提交自动追加写入变更日志；help 列出全部命令。
    /// 顾客实体（位置/半径/向量）为控制台层状态，独立持久化于 customers.json，不修改内核。
    /// </summary>
    internal static class Program
    {
        private static AtmosphereKernelCore _kernel;
        private static PersistenceStore _store;
        private static List<Customer> _customers;
        private static string _customersPath;

        /// <summary>编辑模式元素池：元素类型 → 数量（持久化 data/inventory.json；自由编辑态 = 全局资产（mapsize 回收进）；
        /// level load 后同步为关卡 elements（关卡级资源池），level save 写入关卡 elements 作为可放置额度）。</summary>
        private static Dictionary<string, int> _inventory = new Dictionary<string, int>();

        /// <summary>游玩模式元素池剩余：元素类型 → 可放置剩余（level load 时 = 关卡 Elements 全量；elem place 扣池、elem take 回池，纯内存态，会话目录落盘待后续单元）。</summary>
        private static Dictionary<string, int> _elementPool = new Dictionary<string, int>();

        /// <summary>顾客回收池（mapsize 清板时移入、cust place 放回地图；纯内存态，重启后丢失，与游玩池同语义）。</summary>
        private static List<Customer> _customerPool = new List<Customer>();

        /// <summary>关卡收益字典（收益名 → 累计值，持久化于 customers.json 全局字段）：交互完成按方案 reward 全部键结算累加，重启后保留；旧版 Turnover 字段首次加载时迁移。</summary>
        private static Dictionary<string, double> _earnings = new Dictionary<string, double>();

        /// <summary>布局黑名单（关卡加载时按关卡文件预置指令段自动生成，仅 play 模式生效，编辑模式无视）：产生器 id 元组集 + 地格元素字典 "x,y" → 元素名 → 数量（排除 Character）。</summary>
        private static HashSet<string> _blacklistGenerators = new HashSet<string>();
        private static Dictionary<string, Dictionary<string, int>> _blacklistElements = new Dictionary<string, Dictionary<string, int>>();

        /// <summary>全局帧计数（控制台层）：每 10 帧触发一次顾客倾向回正；运行时状态，重启后重新计数。</summary>
        private static int _frameCount;

        /// <summary>移动图顾客标识符：字符 + 颜色组合（运行时分配，不持久化；加载时按顺序重建）。</summary>
        private struct Marker
        {
            public char Ch;
            public ConsoleColor Color;
            public Marker(char ch, ConsoleColor color) { Ch = ch; Color = color; }
        }

        /// <summary>标识符字符集：实心/空心大圆、菱形、三角（⬤ 为本机终端已实测的大号实心圆）。</summary>
        private static readonly char[] MarkerChars = { '⬤', '○', '◆', '◇', '▲', '△' };

        /// <summary>标识符颜色集：16 色中排除 Black（默认黑底不可见），其余 15 色。</summary>
        private static readonly ConsoleColor[] MarkerColors =
        {
            ConsoleColor.DarkBlue, ConsoleColor.DarkGreen, ConsoleColor.DarkCyan, ConsoleColor.DarkRed,
            ConsoleColor.DarkMagenta, ConsoleColor.DarkYellow, ConsoleColor.Gray, ConsoleColor.DarkGray,
            ConsoleColor.Blue, ConsoleColor.Green, ConsoleColor.Cyan, ConsoleColor.Red,
            ConsoleColor.Magenta, ConsoleColor.Yellow, ConsoleColor.White
        };

        /// <summary>标识符组合池：15 色 × 6 字符 = 90 组合（颜色在外层、字符在内层，保证相邻顾客颜色优先错开）。</summary>
        private static readonly Marker[] MarkerPool = BuildMarkerPool();

        private static Marker[] BuildMarkerPool()
        {
            var pool = new Marker[MarkerColors.Length * MarkerChars.Length];
            int k = 0;
            foreach (ConsoleColor color in MarkerColors)
            {
                foreach (char ch in MarkerChars) { pool[k++] = new Marker(ch, color); }
            }
            return pool;
        }

        /// <summary>顾客 id → 移动图标识符（运行时分配，不持久化；加载时按顺序重建，增删顾客时同步维护）。</summary>
        private static Dictionary<string, Marker> _customerMarkers = new Dictionary<string, Marker>();

        /// <summary>移动图 gridOwner 中氛围产生器格的归属标记（非顾客 id，无冲突可能）。</summary>
        private const string GeneratorOwner = "*GEN*";

        /// <summary>帧输出精简开关：开启后关闭原始氛围/氛围图/顾客倾向图显示，仅保留移动日志与移动图。</summary>
        private static bool _quietMode = false;

        /// <summary>网页模式开关：开启后 PrintMap/PrintMovementMap 直接返回（日志区只保留操作反馈，地图绘制由前端 3D 渲染替代）。</summary>
        private static bool _webMode = false;

        /// <summary>网页推帧串行锁：EmbedIO 多线程请求下保证内核/顾客状态单线程推进。</summary>
        private static readonly object _webLock = new object();

        /// <summary>当前加载的关卡名（level load 设置；null = 未加载关卡/编辑模式）。游玩模式会话按此恢复，切换数据源时重置。</summary>
        private static string _currentLevel;

        /// <summary>当前地图内容来源关卡名（level load 设置；非关卡 reset 清空）。与 _currentLevel 解耦：模式切换不清空，
        /// 是 reset 恢复关卡预设的判断依据（编辑模式下即使切过模式，恢复预设仍回到本关卡）。</summary>
        private static string _levelName;

        // ==================== 会话目录（单元 5：data/session/ 落盘 + 重启恢复） ====================
        /// <summary>会话目录路径（data/session/：meta.json 关卡 ID+模式 / log.jsonl 会话变更日志 / customers.json 顾客+营业额）。</summary>
        private static string _sessionDir;
        private static string _sessionMetaPath;
        private static string _sessionLogPath;
        private static string _sessionCustomersPath;
        private static readonly object _sessionLock = new object();
        /// <summary>会话激活标记：level load 后 true（帧提交写会话日志、顾客落盘走会话文件）；会话作废时 false。</summary>
        private static bool _sessionActive;

        /// <summary>播放历史帧快照（帧号 → 该帧完整输出），供 hist 命令退出播放后回溯。</summary>
        private static readonly List<KeyValuePair<int, string>> _playbackHistory = new List<KeyValuePair<int, string>>();

        /// <summary>顾客实体（控制台层）：位置 + 初始位置 + 搜索半径 + 倾向向量，随帧自动移动。</summary>
        private class Customer
        {
            public string Id { get; set; }
            public int X { get; set; }
            public int Y { get; set; }

            /// <summary>初始位置（cust add 时记录，reset 恢复版面时人物回此位置；旧数据缺失时为 null）。</summary>
            public int? InitX { get; set; }
            public int? InitY { get; set; }

            public int Radius { get; set; }
            public Dictionary<string, float> Vector { get; set; }

            /// <summary>初始倾向向量（cust add 时快照，reset 回退 Vector 至此；旧数据缺失时补记）。</summary>
            public Dictionary<string, float> InitVector { get; set; }

            /// <summary>移动速度：每帧沿目标方向推进的切比雪夫距离格数（默认 1）。</summary>
            public int Speed { get; set; } = 1;

            /// <summary>当前移动目标（持久化，重启后继续未完成决策）；null 表示空闲，下一帧重新决策。</summary>
            public int? TargetX { get; set; }

            /// <summary>当前移动目标（持久化，重启后继续未完成决策）；null 表示空闲，下一帧重新决策。</summary>
            public int? TargetY { get; set; }

            /// <summary>到达目标后的停滞帧数（判定帧 = 停滞第 1 帧做交互判定）；未定义时默认为 1。</summary>
            public int? StallFrames { get; set; }

            /// <summary>进行中交互的产生器 id（持久化，重启后继续计时）；null 表示未在交互。</summary>
            public string InteractionId { get; set; }

            /// <summary>进行中交互的方案序号（config.json 方案顺序即优先级，结算时按序号取当前方案）。</summary>
            public int? InteractionSchemeIndex { get; set; }

            /// <summary>进行中交互剩余帧数（每帧递减，归零时结算 effect）。</summary>
            public int? InteractionRemaining { get; set; }

            /// <summary>到达目标后的剩余停滞帧（运行时状态，不持久化）：到达时置为 StallFrames ?? 1，递减至 0 的当帧执行交互判定。</summary>
            public int? PendingStall { get; set; }
        }

        /// <summary>customers.json 文件结构：全局统计 + 顾客列表（旧版为纯顾客数组，加载时兼容）。</summary>
        private class CustomersFile
        {
            /// <summary>关卡收益字典（收益名 → 累计值）：交互完成按方案 reward 全部键累加，重启后保留。</summary>
            public Dictionary<string, double> Earnings { get; set; }

            /// <summary>旧版累计营业额字段（仅兼容旧文件读取，加载时迁移进 Earnings 后不再作为数据源）。</summary>
            public double Turnover { get; set; }

            public List<Customer> Customers { get; set; }
        }

        /// <summary>会话元数据（data/session/meta.json）：关卡 ID + 模式，重启恢复依据。</summary>
        private class SessionMeta
        {
            /// <summary>会话关联关卡名（level load 设置；关卡文件缺失视为无会话）。</summary>
            public string Level { get; set; }

            /// <summary>会话结束时模式（edit/play），重启后按此恢复。</summary>
            public string Mode { get; set; }
        }

        private static void Main(string[] args)
        {
            // 控制台默认 GBK 编码导致中文输出乱码，统一切换 UTF-8（输入输出对称，保证管道/交互中文无损）
            System.Console.OutputEncoding = System.Text.Encoding.UTF8;
            System.Console.InputEncoding = System.Text.Encoding.UTF8;
            // 双模式：默认网页模式（EmbedIO + 静态前端），--console 参数进入纯 REPL；--port= 配置端口
            bool consoleMode = false;
            int port = 9696;
            foreach (string a in args)
            {
                if (a == "--console") { consoleMode = true; }
                else if (a.StartsWith("--port="))
                {
                    int p;
                    if (int.TryParse(a.Substring(7), out p) && p > 0 && p < 65536) { port = p; }
                }
            }
            if (consoleMode) { RunRepl(); }
            else { RunWeb(port); }
        }

        // ==================== 公共启动 ====================

        /// <summary>读取 JSON 数据文件：BOM 优先；无 BOM 尝试严格 UTF8，失败回退 GBK（兼容老版 GBK 编码数据文件）。</summary>
        private static string ReadJsonText(string path)
        {
            byte[] bytes = System.IO.File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }
            try { return new System.Text.UTF8Encoding(false, true).GetString(bytes); }
            catch (System.Text.DecoderFallbackException) { }
            return System.Text.Encoding.GetEncoding("GBK").GetString(bytes);
        }

        /// <summary>加载数据目录配置与顾客实体（REPL 与 Web 模式共用），失败返回 false。</summary>
        private static bool InitData()
        {
            string dataDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data");
            _store = new PersistenceStore(dataDir);
            var load = _store.Load();
            if (!load.Success)
            {
                System.Console.WriteLine("[启动失败] " + load.Message);
                System.Console.WriteLine("按任意键退出...");
                System.Console.ReadKey();
                return false;
            }
            _kernel = load.Data;
            System.Console.WriteLine("[启动] 地图 " + _kernel.Width + "×" + _kernel.Height);
            System.Console.WriteLine("[启动] config=" + _store.ConfigPath);
            System.Console.WriteLine("[启动] log  =" + _store.LogPath + "（已重放，帧提交自动追加）");
                        _customersPath = Path.Combine(dataDir, "customers.json");
            LoadCustomers();
                        System.Console.WriteLine("[启动] 顾客 " + _customers.Count + " 个（" + _customersPath + "）");
            // 会话目录路径（data/session/：meta 关卡ID+模式 / log 会话变更 / customers 顾客+营业额）
            _sessionDir = Path.Combine(dataDir, "session");
            _sessionMetaPath = Path.Combine(_sessionDir, "meta.json");
            _sessionLogPath = Path.Combine(_sessionDir, "log.jsonl");
            _sessionCustomersPath = Path.Combine(_sessionDir, "customers.json");
            // 编辑库存加载（不存在 = 空库存）
            string inventoryPath = Path.Combine(dataDir, "inventory.json");
            if (File.Exists(inventoryPath))
            {
                try
                {
                    _inventory = JsonConvert.DeserializeObject<Dictionary<string, int>>(ReadJsonText(inventoryPath))
                        ?? new Dictionary<string, int>();
                }
                catch (Exception e)
                {
                    System.Console.WriteLine("[警告] inventory.json 解析失败，忽略: " + e.Message);
                }
            }
            System.Console.WriteLine("[启动] 库存 " + _inventory.Count + " 类（" + inventoryPath + "）");
            // 顾客角色元素对齐：顾客所在格缺角色元素则补 1（入队，随下帧提交）
            AlignCustomerElements();
            var gens = _kernel.GetAllGenerators();
            if (gens.Success) { System.Console.WriteLine("[启动] 产生器 " + gens.Data.Count + " 个（config 注册）"); }
            // 会话恢复：data/session/ 存在有效会话（meta + 关卡文件存在）时自动恢复游玩状态
            TryRestoreSession();
            return true;
        }

        // ==================== Web 模式 ====================

        /// <summary>网页模式：启动 EmbedIO 内嵌服务器（静态前端 + REST API），自动打开浏览器，Ctrl+C 退出。</summary>
        private static void RunWeb(int port)
        {
            System.Console.WriteLine("==== AtmosphereKernel Web ====");
            if (!InitData()) { return; }
            string wwwroot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wwwroot");
            if (!Directory.Exists(wwwroot)) { Directory.CreateDirectory(wwwroot); }
            var server = new WebServer(port)
                .WithWebApi("/api", m => m.RegisterController(() => new AtmosphereApiController()))
                .WithStaticFolder("/", wwwroot, true);
            server.RunAsync();
            string url = "http://localhost:" + port + "/";
            System.Console.WriteLine("[web] 服务已启动: " + url + "（Ctrl+C 退出，--console 参数进入纯 REPL 模式）");
            try
            {
                // 默认浏览器打开控制台（无默认浏览器/无桌面环境时忽略）
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
            // 阻塞等待进程退出（Ctrl+C 终止进程，服务器随进程销毁）
            new System.Threading.ManualResetEventSlim().Wait();
        }

        /// <summary>执行一帧并返回完整快照（POST /api/frame）。串行锁内推进 + 捕获输出 + 快照。</summary>
        internal static SnapshotResponse ExecuteFrameForWeb()
        {
            lock (_webLock)
            {
                // 推帧前记录顾客旧位置，用于前端移动动画与轨迹线的起止点
                var oldPos = new Dictionary<string, int[]>();
                foreach (Customer c in _customers) { oldPos[c.Id] = new int[] { c.X, c.Y }; }
                // 捕获本帧全部输出（_webMode 下 PrintMap/PrintMovementMap 不绘制），作为日志区反馈
                var sb = new System.Text.StringBuilder();
                var writer = new System.IO.StringWriter(sb);
                var original = System.Console.Out;
                bool savedWeb = _webMode;
                _webMode = true;
                System.Console.SetOut(writer);
                try
                {
                    System.Console.WriteLine("──────── 帧 " + (_frameCount + 1) + " ────────");
                    AdvanceFrameAndMoveCustomers();
                }
                catch (Exception e)
                {
                    // 推帧异常兜底：返回 JSON 错误行而非 500 HTML（前端 .json() 可直接解析）
                    sb.AppendLine("[错误] 推帧异常: " + e.Message);
                }
                finally
                {
                    System.Console.SetOut(original);
                    _webMode = savedWeb;
                }
                return BuildSnapshot(sb.ToString(), oldPos);
            }
        }

        /// <summary>执行网页命令（POST /api/command）：串行锁内捕获命令输出 + 返回完整快照。</summary>
        internal static SnapshotResponse ExecuteCommandForWeb(string cmdLine)
        {
            lock (_webLock)
            {
                var sb = new System.Text.StringBuilder();
                var writer = new System.IO.StringWriter(sb);
                var original = System.Console.Out;
                bool savedWeb = _webMode;
                _webMode = true;
                System.Console.SetOut(writer);
                try
                {
                    string[] parts = cmdLine.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) { sb.AppendLine("[错误] 空命令"); }
                    else if (!Dispatch(parts[0], parts)) { sb.AppendLine("[错误] 未知命令: " + parts[0]); }
                    // 事务提交：内核变更（元素/产生器/维度）入队后需 EnterNextFrame 提交才生效；
                    // 此处仅提交不移动顾客、不推进帧号，保证管理表单操作立即可见且无副作用。
                    if (_kernel.HasPendingChanges) { _kernel.EnterNextFrame(); }
                }
                catch (Exception e)
                {
                    // 命令解析/执行异常（如向量 token 缺冒号）：与 REPL 一致返回错误行，
                    // 避免异常穿透 EmbedIO 返回 500 HTML 导致前端 JSON 解析失败
                    sb.AppendLine("[错误] " + e.Message);
                }
                finally
                {
                    System.Console.SetOut(original);
                    _webMode = savedWeb;
                }
                return BuildSnapshot(sb.ToString(), null);
            }
        }

        /// <summary>当前状态快照（GET /api/state），不推帧。</summary>
        internal static SnapshotResponse BuildStateSnapshot()
        {
            lock (_webLock) { return BuildSnapshot(null, null); }
        }

        /// <summary>构建快照：维度矩阵 + 顾客 + 产生器；frameOutput 非 null 时附带本帧日志行，oldPos 非 null 时生成移动记录。</summary>
        private static SnapshotResponse BuildSnapshot(string frameOutput, Dictionary<string, int[]> oldPos)
        {
            var resp = new SnapshotResponse { Success = true };
            try
            {
                resp.Frame = _frameCount;
                resp.Width = _kernel.Width;
                resp.Height = _kernel.Height;
                // 兼容字段 = "营业额"键（缺失时兑底旧英文键），供旧前端过渡读取
                double legacyTurnover;
                if (!_earnings.TryGetValue("营业额", out legacyTurnover)) { _earnings.TryGetValue("turnover", out legacyTurnover); }
                resp.Earnings = new Dictionary<string, double>(_earnings);
                resp.Turnover = legacyTurnover;
                resp.BlacklistGenerators = new List<string>(_blacklistGenerators).ToArray();
                resp.BlacklistElements = new Dictionary<string, Dictionary<string, int>>(_blacklistElements);
                resp.Levels = ListLevels();
                resp.CurrentLevel = _currentLevel;
                resp.Mode = _mode;
                resp.Pool = new Dictionary<string, int>(_elementPool);
                resp.Inventory = new Dictionary<string, int>(_inventory);
                var raw = _kernel.GetRawAtmosphereMap();
                var conv = _kernel.GetConvolvedAtmosphereMap();
                if (raw.Success && conv.Success)
                {
                    var dims = new List<string>();
                    var rawLayers = new Dictionary<string, float[][]>();
                    var convLayers = new Dictionary<string, float[][]>();
                    foreach (KeyValuePair<string, float[,]> kv in raw.Data)
                    {
                        dims.Add(kv.Key);
                        rawLayers[kv.Key] = ToJagged(kv.Value);
                        float[,] c;
                        if (conv.Data.TryGetValue(kv.Key, out c)) { convLayers[kv.Key] = ToJagged(c); }
                    }
                    resp.Dimensions = dims.ToArray();
                    resp.Kernels = new Dictionary<string, double[]>();
                    foreach (string d in dims)
                    {
                        var kk = _kernel.GetKernel(d);
                        if (kk.Success) { resp.Kernels[d] = kk.Data; }
                    }
                    resp.Raw = rawLayers;
                    resp.Conv = convLayers;
                }
                else
                {
                    resp.Success = false;
                    resp.Message = raw.Success ? conv.Message : raw.Message;
                }
                var gens = _kernel.GetAllGenerators();
                var elems = _kernel.GetCellElements();
                if (elems.Success) { resp.Elements = elems.Data; }
                resp.Customers = new List<CustomerDto>();
                foreach (Customer c in _customers)
                {
                    resp.Customers.Add(ToCustomerDto(c, gens.Success ? gens.Data : null));
                }
                // 顾客回收池（mapsize 回收、cust place 放回），前端回收池列表渲染
                resp.CustomerPool = new List<CustomerDto>();
                foreach (Customer c in _customerPool)
                {
                    resp.CustomerPool.Add(ToCustomerDto(c, null));
                }
                resp.Generators = new List<GeneratorDto>();
                if (gens.Success)
                {
                    foreach (GeneratorConfig g in gens.Data)
                    {
                        var pos = _kernel.GetGeneratorPosition(g.Id);
                        bool placed = pos.Success && pos.Data != null && pos.Data.Length == 2 && pos.Data[0] >= 0 && pos.Data[1] >= 0;
                        resp.Generators.Add(new GeneratorDto
                        {
                            Id = g.Id, Range = g.Range,
                            X = placed ? pos.Data[0] : -1, Y = placed ? pos.Data[1] : -1,
                            InteractionCount = g.Interactions == null ? 0 : g.Interactions.Count,
                            Placed = placed,
                            Rules = g.Rules == null ? new List<GeneratorRuleDto>() : g.Rules.ConvertAll(
                                r => new GeneratorRuleDto { Element = r.Element, Dimension = r.Dimension, Weight = (int)r.Weight }),
                            Schemes = (g.Interactions == null) ? new List<GeneratorSchemeDto>() : g.Interactions.ConvertAll(
                                sch => new GeneratorSchemeDto
                                {
                                    Id = sch.Id, Duration = sch.Duration, Trigger = sch.Trigger, Effect = sch.Effect, Reward = sch.Reward
                                })
                        });
                    }
                }
                resp.Moves = new List<MoveDto>();
                resp.LogLines = new List<string>();
                if (frameOutput != null)
                {
                    foreach (string ln in frameOutput.Split('\n'))
                    {
                        string t = ln.TrimEnd('\r');
                        if (t.Length > 0) { resp.LogLines.Add(t); }
                    }
                }
                if (oldPos != null)
                {
                    foreach (Customer c in _customers)
                    {
                        int[] op;
                        if (oldPos.TryGetValue(c.Id, out op) && (op[0] != c.X || op[1] != c.Y))
                        {
                            resp.Moves.Add(new MoveDto { Id = c.Id, FromX = op[0], FromY = op[1], ToX = c.X, ToY = c.Y });
                        }
                    }
                }
            }
            catch (Exception e)
            {
                resp.Success = false;
                resp.Message = e.Message;
            }
            return resp;
        }

        /// <summary>顾客实体 → 快照 DTO（回收池顾客无交互，InteractionTotal 为 null；marker 缺失时用默认值）。</summary>
        private static CustomerDto ToCustomerDto(Customer c, List<GeneratorConfig> gens)
        {
            Marker mk;
            _customerMarkers.TryGetValue(c.Id, out mk);
            // 交互总帧数 = 交互产生器对应方案的 Duration（前端倒计时分母）；同处取方案 id（标签展示）
            int? total = null;
            string schemeId = null;
            if (c.InteractionId != null && gens != null)
            {
                foreach (GeneratorConfig g in gens)
                {
                    if (g.Id == c.InteractionId && g.Interactions != null && c.InteractionSchemeIndex.HasValue
                        && c.InteractionSchemeIndex.Value >= 0 && c.InteractionSchemeIndex.Value < g.Interactions.Count)
                    {
                        total = g.Interactions[c.InteractionSchemeIndex.Value].Duration;
                        schemeId = g.Interactions[c.InteractionSchemeIndex.Value].Id;
                        break;
                    }
                }
            }
            return new CustomerDto
            {
                Id = c.Id, X = c.X, Y = c.Y, Radius = c.Radius, Speed = c.Speed,
                Vector = c.Vector, InitVector = c.InitVector,
                TargetX = c.TargetX, TargetY = c.TargetY, StallFrames = c.StallFrames,
                InteractionId = c.InteractionId, InteractionSchemeIndex = c.InteractionSchemeIndex,
                InteractionSchemeId = schemeId,
                InteractionRemaining = c.InteractionRemaining,
                InteractionTotal = total,
                MarkerChar = (int)mk.Ch, MarkerColor = (int)mk.Color
            };
        }

        /// <summary>二维数组转锯齿数组（JSON 序列化兼容，Newtonsoft 对多维数组支持不佳）。
        /// 内核矩阵语义为 [x, y]（第一维列/x），输出统一为 [y][x]（行 = y，列 = x），
        /// 与前端 paintHeatLayer 的 [y][x] 布局约定一致（转置输入，否则热力图整体镜像）。</summary>
        private static float[][] ToJagged(float[,] m)
        {
            int w = m.GetLength(0);
            int h = m.GetLength(1);
            var r = new float[h][];
            for (int y = 0; y < h; y++)
            {
                r[y] = new float[w];
                for (int x = 0; x < w; x++) { r[y][x] = m[x, y]; }
            }
            return r;
        }

        // ==================== REPL 主循环 ====================

        private static void RunRepl()
        {
            System.Console.WriteLine("==== AtmosphereKernel REPL ====");
            if (!InitData()) { return; }
            System.Console.WriteLine("输入 help 查看全部命令");

            while (true)
            {
                System.Console.Write("> ");
                string line = System.Console.ReadLine();
                if (line == null) { break; }
                line = line.Trim();
                if (line.Length == 0) { continue; }
                string[] parts = line.Split(new char[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                string cmd = parts[0].ToLowerInvariant();
                if (cmd == "quit" || cmd == "exit" || cmd == "q") { break; }
                try
                {
                    if (!Dispatch(cmd, parts))
                    {
                        System.Console.WriteLine("[未知命令] " + cmd + "，输入 help 查看全部命令");
                    }
                }
                catch (Exception e)
                {
                    System.Console.WriteLine("[错误] " + e.Message);
                }
            }
            System.Console.WriteLine("已退出，变更已随帧提交写入变更日志。");
        }

        /// <summary>命令分发，返回是否识别该命令。</summary>
        private static bool Dispatch(string cmd, string[] parts)
        {
            // 游玩模式权限拦截：仅放行白名单命令（编辑类操作返回权限提示）
            if (_mode == "play" && !PlayModeAllowed(cmd, parts))
            {
                System.Console.WriteLine("[权限] 游玩模式禁止: " + cmd + "（mode edit 切回编辑模式）");
                return true;
            }
            // elem 双池语义：edit 模式池 = 库存（_inventory，mapsize 回收/level save 并入），play 模式池 = 关卡元素池（_elementPool）
            switch (cmd)
            {
                case "help": PrintHelp(); return true;
                case "add": case "remove": case "set": return ChangeElement(cmd, parts);
                case "get": return QueryElement(parts);
                case "gen": return GeneratorCommand(parts);
                case "dim": return DimensionCommand(parts);
                case "target": return MoveTarget(parts);
                case "tendency": return Tendency(parts);
                case "maps": PrintMaps(); return true;
                case "frame": return NextFrame();
                case "quiet": return ToggleQuiet();
                case "play": return AutoPlay();
                case "hist": return PlaybackHistory(parts);
                case "pending": PrintPending(); return true;
                case "cust": return CustomerCommand(parts);
                case "preset": return PresetCommand(parts);
                case "mode": return ModeCommand(parts);
                case "demo": return Demo();
                case "randtest": return RandomTest();
                case "eval": return Eval(parts);
                case "reset": return Reset();
                case "mapsize": return MapSizeCommand(parts);
                case "level": return LevelCommand(parts);
                case "inventory": return InventoryCommand(parts);
                case "elem": return ElementCommand(parts);
                default: return false;
            }
        }

        // ==================== API-1：地格元素 ====================

        private static bool ChangeElement(string op, string[] parts)
        {
            if (parts.Length != 5)
            {
                System.Console.WriteLine("用法: " + op + " <x> <y> <元素> <数量>");
                return true;
            }
            string usage = op + " <x> <y> <元素> <数量>";
            int x = ParseInt(parts[1], usage);
            int y = ParseInt(parts[2], usage);
            string element = parts[3];
            int count = ParseInt(parts[4], usage);
            KernelResult result;
            if (op == "add") { result = _kernel.AddElement(x, y, element, count); }
            else if (op == "remove") { result = _kernel.RemoveElement(x, y, element, count); }
            else { result = _kernel.SetElement(x, y, element, count); }
            System.Console.WriteLine(result);
            return true;
        }

        private static bool QueryElement(string[] parts)
        {
            if (parts.Length != 4)
            {
                System.Console.WriteLine("用法: get <x> <y> <元素>");
                return true;
            }
            string usage = "get <x> <y> <元素>";
            int x = ParseInt(parts[1], usage);
            int y = ParseInt(parts[2], usage);
            var result = _kernel.GetElementCount(x, y, parts[3]);
            System.Console.WriteLine(result.Success ? "[OK] (" + x + "," + y + ") " + parts[3] + " 数量: " + result.Data
                                                    : (object)result);
            return true;
        }

        // ==================== API-2：产生器 ====================

        private static bool GeneratorCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: gen <add|place|list|get|remove|range> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "add": // gen add <id> <range> <元素:维度:权重[,元素:维度:权重...]>
                    if (parts.Length < 5)
                    {
                        System.Console.WriteLine("用法: gen add <id> <range> <元素:维度:权重[,元素:维度:权重...]>");
                        return true;
                    }
                    int range = ParseInt(parts[3], "gen add <id> <range> <规则>");
                    var rules = new List<GeneratorRule>();
                    foreach (string token in parts[4].Split(','))
                    {
                        string[] t = token.Split(':');
                        if (t.Length != 3) { throw new ArgumentException("规则格式应为 元素:维度:权重，如 Dancer:情色:4"); }
                        rules.Add(new GeneratorRule { Element = t[0], Dimension = t[1], Weight = int.Parse(t[2]) });
                    }
                    System.Console.WriteLine(_kernel.RegisterGenerator(new GeneratorConfig
                    {
                        Id = parts[2],
                        Range = range,
                        Rules = rules
                    }));
                    return true;

                case "place": // gen place <id> <x> <y>
                    if (parts.Length != 5)
                    {
                        System.Console.WriteLine("用法: gen place <id> <x> <y>");
                        return true;
                    }
                    string usage = "gen place <id> <x> <y>";
                    System.Console.WriteLine(_kernel.PlaceGenerator(parts[2], ParseInt(parts[3], usage), ParseInt(parts[4], usage)));
                    return true;

                case "list": // gen list
                    var all = _kernel.GetAllGenerators();
                    if (!all.Success) { System.Console.WriteLine(all); return true; }
                    foreach (GeneratorConfig g in all.Data)
                    {
                        System.Console.WriteLine("  " + g.Id + "  range=" + g.Range);
                        foreach (GeneratorRule r in g.Rules)
                        {
                            System.Console.WriteLine("      " + r.Element + " → " + r.Dimension + " ×" + r.Weight);
                        }
                        PrintInteractions(g);
                    }
                    return true;

                case "get": // gen get <id>
                    if (parts.Length != 3)
                    {
                        System.Console.WriteLine("用法: gen get <id>");
                        return true;
                    }
                    var one = _kernel.GetGenerator(parts[2]);
                    if (!one.Success) { System.Console.WriteLine(one); return true; }
                    GeneratorConfig g2 = one.Data;
                    System.Console.WriteLine("  " + g2.Id + "  range=" + g2.Range);
                    foreach (GeneratorRule r in g2.Rules)
                    {
                        System.Console.WriteLine("      " + r.Element + " → " + r.Dimension + " ×" + r.Weight);
                    }
                    PrintInteractions(g2);
                    return true;

                case "remove": // gen remove <id>
                    if (parts.Length != 3)
                    {
                        System.Console.WriteLine("用法: gen remove <id>");
                        return true;
                    }
                    System.Console.WriteLine(_kernel.RemoveGenerator(parts[2]));
                    return true;

                case "unplace": // gen unplace <id>
                    if (parts.Length != 3)
                    {
                        System.Console.WriteLine("用法: gen unplace <id>（取消放置保留注册，gen place 可重新放置）");
                        return true;
                    }
                    // 黑名单检查（仅 play 模式）：关卡预置产生器不允许回收（移动 = 回收再放置，同样受限）
                    if (_mode == "play" && _blacklistGenerators.Contains(parts[2]))
                    {
                        System.Console.WriteLine("[拒绝] play 模式: " + parts[2] + " 属关卡预置（黑名单），不允许回收或移动");
                        return true;
                    }
                    System.Console.WriteLine(_kernel.UnplaceGenerator(parts[2]));
                    return true;

                case "range": // gen range <id> <range>
                    if (parts.Length != 4)
                    {
                        System.Console.WriteLine("用法: gen range <id> <range>");
                        return true;
                    }
                    System.Console.WriteLine(_kernel.SetGeneratorRange(parts[2], ParseInt(parts[3], "gen range <id> <range>")));
                    return true;

                case "scheme": // gen scheme <id> <触发向量> <影响向量> [duration] [收益向量] [方案id]
                    if (parts.Length < 5)
                    {
                        System.Console.WriteLine("用法: gen scheme <id> <触发向量> <影响向量> [duration] [收益向量] [方案id]");
                        return true;
                    }
                    var scheme = new InteractionScheme
                    {
                        Duration = parts.Length >= 6 ? ParseInt(parts[5], "gen scheme <id> <触发向量> <影响向量> [duration] [收益向量] [方案id]") : 1
                    };
                    ParseSchemeVector(scheme.Trigger, parts[3], "触发向量");
                    ParseSchemeVector(scheme.Effect, parts[4], "影响向量");
                    if (parts.Length >= 7) { ParseSchemeReward(scheme.Reward, parts[6]); }
                    if (parts.Length >= 8) { scheme.Id = parts[7]; }   // 尾参方案 id（可选）：缺省由内核自动生成 S1/S2…
                    System.Console.WriteLine(_kernel.AddInteractionScheme(parts[2], scheme));
                    return true;

                default:
                    System.Console.WriteLine("[未知子命令] gen " + sub);
                    return true;
            }
        }

        /// <summary>解析方案向量 维度:值[,维度:值...]（值整体保留，触发向量自带操作符）。</summary>
        private static void ParseSchemeVector(Dictionary<string, string> dict, string text, string what)
        {
            foreach (string token in text.Split(','))
            {
                int idx = token.IndexOf(':');
                if (idx <= 0 || idx == token.Length - 1)
                {
                    throw new ArgumentException(what + "格式应为 维度:值[,维度:值...]，如 拥挤:<-5,酒意:>音乐");
                }
                dict[token.Substring(0, idx)] = token.Substring(idx + 1);
            }
        }

        /// <summary>解析方案收益向量 收益名:数值[,收益名:数值...]（数值须 >= 0）。</summary>
        private static void ParseSchemeReward(Dictionary<string, double> dict, string text)
        {
            foreach (string token in text.Split(','))
            {
                int idx = token.IndexOf(':');
                if (idx <= 0 || idx == token.Length - 1)
                {
                    throw new ArgumentException("收益向量格式应为 收益名:数值[,收益名:数值...]，如 turnover:80");
                }
                double v;
                if (!double.TryParse(token.Substring(idx + 1), out v) || v < 0)
                {
                    throw new ArgumentException("收益数值须为 >= 0 的数字: " + token);
                }
                dict[token.Substring(0, idx)] = v;
            }
        }

        /// <summary>打印产生器交互方案（gen list/get 共用）：无方案显示（无），非空逐组显示触发规则与交互影响。</summary>
        private static void PrintInteractions(GeneratorConfig g)
        {
            if (g.Interactions == null || g.Interactions.Count == 0)
            {
                System.Console.WriteLine("      交互方案: （无）");
                return;
            }
            for (int i = 0; i < g.Interactions.Count; i++)
            {
                InteractionScheme sch = g.Interactions[i];
                System.Console.WriteLine("      交互方案[" + (i + 1) + "]: " + sch);
            }
        }

        // ==================== API-4：维度 ====================

        private static bool DimensionCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: dim <add|kernel> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "add": // dim add <name> [核(逗号分隔扁平数组, 可选, 默认3×3全1)]
                    if (parts.Length < 3)
                    {
                        System.Console.WriteLine("用法: dim add <name> [核(逗号分隔, 默认3×3全1)]");
                        return true;
                    }
                    double[] kernel = (parts.Length >= 4) ? ParseKernel(parts[3]) : null;
                    System.Console.WriteLine(_kernel.AddDimension(parts[2], kernel));
                    return true;

                case "kernel": // dim kernel <name> [核(逗号分隔扁平数组, 省略=重置默认3×3全1)]
                    if (parts.Length < 3)
                    {
                        System.Console.WriteLine("用法: dim kernel <name> [核(逗号分隔扁平数组, 省略=重置默认3×3全1)]");
                        return true;
                    }
                    double[] kernel2 = (parts.Length >= 4) ? ParseKernel(parts[3]) : new double[] { 1, 1, 1, 1, 1, 1, 1, 1, 1 };
                    System.Console.WriteLine(_kernel.SetKernel(parts[2], kernel2));
                    return true;

                default:
                    System.Console.WriteLine("[未知子命令] dim " + sub);
                    return true;
            }
        }

        // ==================== API-3：顾客倾向 ====================

        private static bool MoveTarget(string[] parts)
        {
            if (parts.Length != 5)
            {
                System.Console.WriteLine("用法: target <x> <y> <radius> <维度:值[,维度:值...]>");
                return true;
            }
            string usage = "target <x> <y> <radius> <向量>";
            int x = ParseInt(parts[1], usage);
            int y = ParseInt(parts[2], usage);
            int radius = ParseInt(parts[3], usage);
            Dictionary<string, float> vector = ParseVector(parts[4]);
            var tend = _kernel.GetTendencyMap(vector);
            if (tend.Success) { PrintMap("顾客倾向图", tend.Data); }
            PrintMoveResult(x, y, radius, _kernel.ComputeMoveTarget(x, y, radius, vector));
            return true;
        }

        /// <summary>打印移动结果：移动前位置、搜索半径、搜索出的目标位置与点积。</summary>
        private static void PrintMoveResult(int x, int y, int radius, KernelResult<MoveTarget> result)
        {
            if (result.Success)
            {
                System.Console.WriteLine("[OK] 移动目标: 起点(" + x + "," + y + ") 半径" + radius
                    + " → 目标 (" + result.Data.X + "," + result.Data.Y + ") 点积=" + result.Data.Score.ToString("0.###"));
            }
            else
            {
                System.Console.WriteLine(result);
            }
        }

        private static bool Tendency(string[] parts)
        {
            if (parts.Length != 2)
            {
                System.Console.WriteLine("用法: tendency <维度:值[,维度:值...]>");
                return true;
            }
            var tend = _kernel.GetTendencyMap(ParseVector(parts[1]));
            if (!tend.Success) { System.Console.WriteLine(tend); return true; }
            PrintMap("顾客倾向图", tend.Data);
            return true;
        }

        // ==================== API-5/6/7：氛围图 / 帧 / 待定变更 ====================

        private static void PrintMaps()
        {
            var raw = _kernel.GetRawAtmosphereMap();
            var conv = _kernel.GetConvolvedAtmosphereMap();
            if (!raw.Success || !conv.Success)
            {
                System.Console.WriteLine("[错误] " + (raw.Success ? conv.Message : raw.Message));
                return;
            }
            foreach (string dim in raw.Data.Keys)
            {
                PrintMap("原始氛围矩阵[" + dim + "]", raw.Data[dim]);
                PrintMap("卷积氛围矩阵[" + dim + "]", conv.Data[dim]);
            }
        }

        /// <summary>切换帧输出精简模式（quiet）：关闭氛围图/倾向图显示，仅保留移动日志与移动图。</summary>
        private static bool ToggleQuiet()
        {
            _quietMode = !_quietMode;
            System.Console.WriteLine(_quietMode ? "[quiet] 已开启：帧输出精简（仅移动日志+移动图）" : "[quiet] 已关闭：恢复氛围图/倾向图显示");
            return true;
        }

        /// <summary>自动播放：以 1 帧/秒循环推进（自动按精简模式输出），按 q 退出回单帧模式。</summary>
        /// <remarks>
        /// 播放区原地重绘（光标定位覆盖不滚动，避免终端滚动闪动）；每帧快照入内存，
        /// 退出后可用 hist &lt;帧号&gt; 回溯任意帧；输入重定向时降级为追加输出并 60 帧自动退出。
        /// </remarks>
        private static bool AutoPlay()
        {
            bool saved = _quietMode;
            _quietMode = true;
            bool redirected = System.Console.IsInputRedirected;
            System.Console.WriteLine("[play] 自动播放 1 帧/秒，按 q 键退出..."
                + (redirected ? "（输入重定向，60 帧后自动退出）" : ""));
            // 播放区起点：当前光标下一行；重定向/无控制台时 CursorTop 不可用 → 降级追加模式
            int startRow = -1;
            try { startRow = System.Console.CursorTop; } catch { startRow = -1; }
            bool inPlace = startRow >= 0;
            int prevBlockLines = 0;
            int frames = 0;
            try
            {
                while (true)
                {
                    if (!redirected)
                    {
                        try
                        {
                            if (System.Console.KeyAvailable)
                            {
                                var key = System.Console.ReadKey(true);
                                if (key.KeyChar == 'q' || key.KeyChar == 'Q')
                                {
                                    break;
                                }
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            // stdin 重定向导致 KeyAvailable 不可用：降级为自动退出模式
                            redirected = true;
                        }
                    }
                    // 帧输出缓存：帧标题+本帧全部输出先写入缓存，帧结束时一并处理（防行级闪烁）
                    var sb = new System.Text.StringBuilder();
                    var writer = new System.IO.StringWriter(sb);
                    var original = System.Console.Out;
                    System.Console.SetOut(writer);
                    try
                    {
                        System.Console.WriteLine("──────── 帧 " + (frames + 1) + " ────────");
                        AdvanceFrameAndMoveCustomers();
                    }
                    finally
                    {
                        System.Console.SetOut(original);
                    }
                    string block = sb.ToString();
                    // 行数按实际输出行计（末尾换行不算行），保证帧区高度判断精确
                    int blockLines = block.Length == 0 ? 0 : block.Split('\n').Length - (block.EndsWith("\n") ? 1 : 0);
                    // 帧快照（供退出后 hist 回溯）
                    _playbackHistory.Add(new KeyValuePair<int, string>(frames + 1, block));
                    if (inPlace)
                    {
                        try
                        {
                            // 原地重绘：光标回播放区顶 → 覆盖输出本帧 → 擦除上帧多余行 → 光标复位
                            System.Console.SetCursorPosition(0, startRow);
                            System.Console.Write(block);
                            if (prevBlockLines > blockLines)
                            {
                                int width = 80;
                                try { width = System.Console.WindowWidth; } catch { }
                                for (int i = 0; i < prevBlockLines - blockLines; i++)
                                {
                                    System.Console.WriteLine(new string(' ', Math.Max(1, width - 1)));
                                }
                            }
                            System.Console.SetCursorPosition(0, startRow);
                            prevBlockLines = blockLines;
                        }
                        catch
                        {
                            // 光标操作不可用（重定向/无控制台）：降级为追加输出
                            inPlace = false;
                            System.Console.Write(block);
                        }
                    }
                    else
                    {
                        System.Console.Write(block);
                    }
                    frames++;
                    if (redirected && frames >= 60)
                    {
                        System.Console.WriteLine("[play] 输入重定向，自动退出");
                        return true;
                    }
                    System.Threading.Thread.Sleep(1000);
                }
            }
            finally
            {
                _quietMode = saved;
            }
            // 退出播放：光标移到播放区底部之后，避免覆盖历史帧
            if (inPlace)
            {
                try { System.Console.SetCursorPosition(0, startRow + Math.Max(prevBlockLines, 1)); } catch { }
            }
            System.Console.WriteLine("[play] 已退出，回到单帧指令模式（hist 查看播放帧快照）");
            return true;
        }

        /// <summary>hist [帧号]：列出播放历史帧或查看指定帧完整输出（退出播放后回溯用）。</summary>
        private static bool PlaybackHistory(string[] parts)
        {
            if (_playbackHistory.Count == 0)
            {
                System.Console.WriteLine("[hist] 暂无播放历史，先执行 play");
                return true;
            }
            if (parts.Length >= 2)
            {
                int n;
                if (int.TryParse(parts[1], out n))
                {
                    var hit = _playbackHistory.Find(kv => kv.Key == n);
                    if (hit.Key == 0)
                    {
                        System.Console.WriteLine("[hist] 无帧 " + n + "（范围 " + _playbackHistory[0].Key + "-"
                            + _playbackHistory[_playbackHistory.Count - 1].Key + "）");
                    }
                    else
                    {
                        System.Console.Write(hit.Value);
                    }
                    return true;
                }
            }
            System.Console.WriteLine("[hist] 已记录 " + _playbackHistory.Count + " 帧（"
                + _playbackHistory[0].Key + "-" + _playbackHistory[_playbackHistory.Count - 1].Key
                + "），hist &lt;帧号&gt; 查看该帧完整输出");
            return true;
        }

        private static bool NextFrame()
        {
            AdvanceFrameAndMoveCustomers();
            return true;
        }

        /// <summary>推进一帧并移动所有顾客（frame/demo/randtest 统一入口）。
        /// 提交点在帧尾：移动产生的 Character 元素迁移随本帧快照生效，保证顾客位置/元素层/热力图三者同帧一致
        /// （原帧头提交导致元素与氛围图比顾客位置慢一帧）。</summary>
        private static bool AdvanceFrameAndMoveCustomers()
        {
            // 倾向回正：每 10 帧全局触发一次（在顾客本帧处理前，结算效应不受同帧回正影响）
            _frameCount++;
            if (_frameCount % 10 == 0)
            {
                ApplyTendencyRevert();
            }
            MoveAllCustomers();
            // 帧尾统一提交：本帧待定变更（含顾客移动的 Character 迁移）全部生效并计算氛围图
            var result = _kernel.EnterNextFrame();
            if (!_quietMode) { System.Console.WriteLine(result); }
            if (!result.Success) { return false; }
            if (!_quietMode) { PrintMaps(); }
            return true;
        }

        /// <summary>
        /// 倾向回正（每 10 帧全局触发一次）：顾客向量每个维度向初始状态快照回正 10% 偏差，
        /// 只改 Vector 不改 InitVector；偏差小于阈值时直接归位（避免无限趋近与反复写盘）。
        /// 变更即写 customers.json。
        /// </summary>
        private static void ApplyTendencyRevert()
        {
            bool changed = false;
            foreach (Customer c in _customers)
            {
                foreach (KeyValuePair<string, float> kv in c.InitVector)
                {
                    float v;
                    if (!c.Vector.TryGetValue(kv.Key, out v)) { v = 0f; }
                    float diff = kv.Value - v;
                    if (Math.Abs(diff) < 0.001f)
                    {
                        if (v != kv.Value) { c.Vector[kv.Key] = kv.Value; changed = true; }
                        continue;
                    }
                    c.Vector[kv.Key] = v + diff * 0.1f;
                    changed = true;
                }
            }
            if (changed)
            {
                if (!_quietMode) { System.Console.WriteLine("  [回正] 第" + _frameCount + "帧 顾客向量向初始状态回正10%偏差"); }
                SaveCustomers();
            }
        }

        /// <summary>
        /// 全部顾客本帧处理（控制台层）：交互占用期（不移动）→ 停滞判定帧（不移动，判定交互）→ 移动；
        /// 位置变更即写 customers.json。
        /// </summary>
        private static void MoveAllCustomers()
        {
            if (_customers.Count == 0) { return; }
            bool moved = false;
            var moves = new List<CustomerMove>();
            foreach (Customer c in _customers)
            {
                int fromX = c.X;
                int fromY = c.Y;
                if (c.InteractionId != null)
                {
                    // 交互占用期：不移动、不参与任何判定；剩余帧递减，归零时结算 effect
                    c.InteractionRemaining = (c.InteractionRemaining ?? 0) - 1;
                    if (c.InteractionRemaining > 0)
                    {
                        PrintInteractionLine(c, "交互中: " + c.InteractionId + " 方案[" + ((c.InteractionSchemeIndex ?? 0) + 1) + "] 剩余"
                            + c.InteractionRemaining + "帧");
                    }
                    else
                    {
                        CompleteInteraction(c);
                    }
                    // 未移动但仍在场：以原地记录参与移动图绘制（位置点不消失）
                    moves.Add(new CustomerMove { Id = c.Id, FromX = c.X, FromY = c.Y, ToX = c.X, ToY = c.Y });
                    continue;
                }
                if (c.PendingStall != null)
                {
                    // 停滞期（到达后判定前）：不移动；递减至 0 的当帧执行交互判定
                    c.PendingStall--;
                    if (c.PendingStall > 0)
                    {
                        PrintInteractionLine(c, "停滞中 剩余" + c.PendingStall + "帧（到达后判定前）");
                    }
                    else
                    {
                        c.PendingStall = null;
                        TryInteract(c);
                    }
                    // 未移动但仍在场：以原地记录参与移动图绘制（位置点不消失）
                    moves.Add(new CustomerMove { Id = c.Id, FromX = c.X, FromY = c.Y, ToX = c.X, ToY = c.Y });
                    continue;
                }
                if (c.TargetX.HasValue && c.TargetY.HasValue)
                {
                    // 已有目标：沿切比雪夫方向推进 speed 格，期间不重新决策
                    int remain = Math.Max(Math.Abs(c.TargetX.Value - c.X), Math.Abs(c.TargetY.Value - c.Y));
                    int steps = Math.Min(c.Speed, remain);
                    for (int s = 0; s < steps; s++) { StepToward(c, c.TargetX.Value, c.TargetY.Value); }
                    bool arrived = c.X == c.TargetX.Value && c.Y == c.TargetY.Value;
                    if (arrived)
                    {
                        c.TargetX = null;
                        c.TargetY = null;
                        // 到达目标：进入停滞期（停滞帧数后做交互判定，判定失败才恢复移动决策）
                        c.PendingStall = c.StallFrames ?? 1;
                    }
                    if (_quietMode)
                    {
                        // 精简模式：每顾客固定 1 行（到达标记并入行尾），保证播放帧块行数恒定
                        System.Console.WriteLine("  [" + c.Id + "] (" + fromX + "," + fromY + ") → (" + c.X + "," + c.Y + ")"
                            + " 目标(" + c.TargetX + "," + c.TargetY + ") 速度" + c.Speed + (arrived ? " [到达]" : ""));
                    }
                    else
                    {
                        System.Console.WriteLine("  [移动] " + c.Id + " (" + fromX + "," + fromY + ") → (" + c.X + "," + c.Y + ")"
                            + " 目标 (" + c.TargetX + "," + c.TargetY + ") 速度" + c.Speed);
                        if (arrived)
                        {
                            System.Console.WriteLine("  [到达] " + c.Id + " 抵达目标，停滞" + (c.StallFrames ?? 1) + "帧后判定");
                        }
                    }
                    moves.Add(new CustomerMove { Id = c.Id, FromX = fromX, FromY = fromY, ToX = c.X, ToY = c.Y });
                    moved = true;
                }
                else
                {
                    // 空闲：打印倾向图并重新决策；找到目标当帧立即走第 1 格
                    var tend = _kernel.GetTendencyMap(c.Vector);
                    if (!_quietMode && tend.Success) { PrintMap(c.Id + " 倾向图", tend.Data); }
                    var m = _kernel.ComputeMoveTarget(c.X, c.Y, c.Radius, c.Vector);
                    if (m.Success)
                    {
                        if (m.Data.X != c.X || m.Data.Y != c.Y)
                        {
                            c.TargetX = m.Data.X;
                            c.TargetY = m.Data.Y;
                            StepToward(c, c.TargetX.Value, c.TargetY.Value);
                        }
                        else
                        {
                            // 目标即当前位置（原地停留）：同样视为已到达目标格，进入停滞判定期
                            c.PendingStall = c.StallFrames ?? 1;
                        }
                        if (_quietMode)
                        {
                            // 精简模式：每顾客固定 1 行（决策信息并入），保证播放帧块行数恒定
                            System.Console.WriteLine("  [" + c.Id + "] (" + fromX + "," + fromY + ") → (" + c.X + "," + c.Y + ")"
                                + " 决策→(" + m.Data.X + "," + m.Data.Y + ") 点积=" + m.Data.Score.ToString("0.###"));
                        }
                        else
                        {
                            System.Console.WriteLine("  [决策] " + c.Id + " 起点(" + fromX + "," + fromY + ") 半径" + c.Radius
                                + " → 目标 (" + m.Data.X + "," + m.Data.Y + ") 点积=" + m.Data.Score.ToString("0.###"));
                            if (m.Data.X == c.X && m.Data.Y == c.Y)
                            {
                                System.Console.WriteLine("  [决策] " + c.Id + " 目标即当前位置，原地停留");
                            }
                        }
                        moves.Add(new CustomerMove { Id = c.Id, FromX = fromX, FromY = fromY, ToX = c.X, ToY = c.Y });
                        moved = true;
                    }
                    else if (_quietMode)
                    {
                        System.Console.WriteLine("  [" + c.Id + "] (" + fromX + "," + fromY + ") 移动失败: " + m.Message);
                    }
                    else
                    {
                        System.Console.WriteLine("  [移动] " + c.Id + " 失败: " + m.Message);
                    }
                }
            }
            if (moved) { SaveCustomers(); }
            PrintMovementMap(moves);
        }

        /// <summary>
        /// 停滞判定帧：对顾客所在格范围内所有可交互产生器（Interactions 非空，Chebyshev ≤ range）
        /// 逐方案判定触发条件；多产生器满足随机选一，选中产生器内取首个满足方案；
        /// 成功入交互（写 customers.json）并打印触发行，失败打印判定行后恢复移动。
        /// </summary>
        private static bool TryInteract(Customer c)
        {
            var gens = _kernel.GetAllGenerators();
            if (!gens.Success) { PrintInteractionLine(c, "判定: 产生器查询失败，跳过交互"); return false; }
            var candidates = new List<KeyValuePair<string, int>>();  // 产生器 id → 首个满足方案序号
            foreach (GeneratorConfig g in gens.Data)
            {
                if (g.Interactions == null || g.Interactions.Count == 0) { continue; }
                var pos = _kernel.GetGeneratorPosition(g.Id);
                if (!pos.Success) { continue; }
                int dist = Math.Max(Math.Abs(c.X - pos.Data[0]), Math.Abs(c.Y - pos.Data[1]));
                if (dist > g.Range) { continue; }
                for (int i = 0; i < g.Interactions.Count; i++)
                {
                    if (SchemeTriggerFulfilled(g.Interactions[i], c.Vector))
                    {
                        candidates.Add(new KeyValuePair<string, int>(g.Id, i));
                        break;  // 产生器内取首个满足方案（配置顺序即优先级）
                    }
                }
            }
            if (candidates.Count == 0)
            {
                PrintInteractionLine(c, "判定: 无满足方案，跳过交互恢复移动");
                return false;
            }
            // 多产生器满足 → 随机选一个产生器
            var pick = candidates[_random.Next(candidates.Count)];
            var gen = _kernel.GetGenerator(pick.Key);
            if (!gen.Success || pick.Value >= gen.Data.Interactions.Count)
            {
                PrintInteractionLine(c, "判定: 方案获取失败，跳过交互");
                return false;
            }
            InteractionScheme scheme = gen.Data.Interactions[pick.Value];
            c.InteractionId = pick.Key;
            c.InteractionSchemeIndex = pick.Value;
            c.InteractionRemaining = scheme.Duration;
            PrintInteractionLine(c, "触发: " + pick.Key + " 方案[" + (pick.Value + 1) + "] 剩余" + scheme.Duration + "帧");
            SaveCustomers();
            return true;
        }

        /// <summary>
        /// 方案触发条件是否全部满足：trigger 键 = 维度（顾客向量缺失补 0），值 = &lt;操作符&gt;&lt;表达式&gt;，
        /// 顾客该维度值按操作符与表达式求值结果比较（长操作符 >= &lt;= != 前缀优先）。
        /// </summary>
        private static bool SchemeTriggerFulfilled(InteractionScheme scheme, Dictionary<string, float> vector)
        {
            if (scheme == null || scheme.Trigger == null || scheme.Trigger.Count == 0) { return false; }
            foreach (KeyValuePair<string, string> kv in scheme.Trigger)
            {
                string cond = (kv.Value ?? "").Trim();
                string op = null;
                string expr = cond;
                if (cond.StartsWith(">=")) { op = ">="; expr = cond.Substring(2); }
                else if (cond.StartsWith("<=")) { op = "<="; expr = cond.Substring(2); }
                else if (cond.StartsWith("!=")) { op = "!="; expr = cond.Substring(2); }
                else if (cond.StartsWith(">")) { op = ">"; expr = cond.Substring(1); }
                else if (cond.StartsWith("<")) { op = "<"; expr = cond.Substring(1); }
                else if (cond.StartsWith("=")) { op = "="; expr = cond.Substring(1); }
                if (op == null) { return false; }
                var r = _kernel.EvaluateExpression(expr, vector);
                if (!r.Success) { return false; }
                float cval;
                if (!vector.TryGetValue(kv.Key, out cval)) { cval = 0f; }
                double v = r.Data;
                bool ok = (op == ">=") ? cval >= v : (op == "<=") ? cval <= v : (op == "!=") ? cval != v
                    : (op == ">") ? cval > v : (op == "<") ? cval < v : cval == v;
                if (!ok) { return false; }
            }
            return true;
        }

        /// <summary>
        /// 交互完成结算：按产生器当前方案（持久化于 config.json，重启后一致）应用 effect，
        /// 清空交互状态并写 customers.json；打印结算行（复用移动行位置，不新增行）。
        /// </summary>
        private static void CompleteInteraction(Customer c)
        {
            var gen = _kernel.GetGenerator(c.InteractionId);
            InteractionScheme scheme = null;
            if (gen.Success && c.InteractionSchemeIndex != null
                && c.InteractionSchemeIndex.Value >= 0 && c.InteractionSchemeIndex.Value < gen.Data.Interactions.Count)
            {
                scheme = gen.Data.Interactions[c.InteractionSchemeIndex.Value];
            }
            if (scheme == null)
            {
                PrintInteractionLine(c, "结算: 方案获取失败（" + c.InteractionId + "），交互结束");
            }
            else
            {
                string rewardText = "";
                if (scheme.Reward != null && scheme.Reward.Count > 0)
                {
                    // 收益结算：遍历方案 reward 全部键累加进关卡收益字典（不限营业额；turnover 键日志沿用"营业额"显示名）
                    List<string> parts = new List<string>();
                    foreach (KeyValuePair<string, double> kv in scheme.Reward)
                    {
                        if (kv.Value <= 0) { continue; }
                        double cur;
                        _earnings.TryGetValue(kv.Key, out cur);
                        _earnings[kv.Key] = cur + kv.Value;
                        parts.Add((kv.Key == "turnover" ? "营业额" : kv.Key) + " +" + kv.Value + "（累计 " + _earnings[kv.Key] + "）");
                    }
                    if (parts.Count > 0) { rewardText = "，收益：" + string.Join("，", parts); }
                }
                PrintInteractionLine(c, "结算: " + c.InteractionId + " 方案[" + ((c.InteractionSchemeIndex ?? 0) + 1) + "] "
                    + ApplyEffect(c, scheme) + rewardText);
            }
            c.InteractionId = null;
            c.InteractionSchemeIndex = null;
            c.InteractionRemaining = null;
            SaveCustomers();
        }

        /// <summary>
        /// 应用方案 effect 到顾客向量：值前缀 +/- 为增量（加到当前值），无前缀为覆盖；
        /// 表达式经内核求值（可引用维度）；返回效果明细 "维度:旧→新" 供结算行打印。
        /// </summary>
        private static string ApplyEffect(Customer c, InteractionScheme scheme)
        {
            if (scheme.Effect == null || scheme.Effect.Count == 0) { return "(无效果)"; }
            var sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<string, string> kv in scheme.Effect)
            {
                string exprText = (kv.Value ?? "").Trim();
                bool delta = exprText.StartsWith("+") || exprText.StartsWith("-");
                string expr = delta && exprText.Length > 1 ? exprText.Substring(1) : exprText;
                var r = _kernel.EvaluateExpression(expr, c.Vector);
                if (!r.Success) { continue; }  // 方案已过校验，正常不会失败
                float old;
                if (!c.Vector.TryGetValue(kv.Key, out old)) { old = 0f; }
                // 前缀 +/- 为增量（- 为负增量，符号保留），无前缀为覆盖
                float sign = exprText.StartsWith("-") ? -1f : 1f;
                float nv = delta ? old + sign * (float)r.Data : (float)r.Data;
                c.Vector[kv.Key] = nv;
                sb.Append(kv.Key + ":" + old + "→" + nv + " ");
            }
            return sb.ToString().Trim();
        }

        /// <summary>交互/停滞事件行：复用顾客移动目标行位置（每顾客每帧至多 1 行，不新增行）。</summary>
        private static void PrintInteractionLine(Customer c, string text)
        {
            if (_quietMode)
            {
                System.Console.WriteLine("  [" + c.Id + "] " + text);
            }
            else
            {
                System.Console.WriteLine("  [交互] " + c.Id + " " + text);
            }
        }

        /// <summary>向目标 (tx,ty) 走 1 步（切比雪夫方向）：旧格删角色元素、新格加角色元素（入队，随本帧帧尾提交，
        /// 保证元素层/热力图与顾客位置同帧生效）。</summary>
        private static bool StepToward(Customer c, int tx, int ty)
        {
            int dx = Math.Sign(tx - c.X);
            int dy = Math.Sign(ty - c.Y);
            if (dx == 0 && dy == 0) { return false; }
            int nx = c.X + dx;
            int ny = c.Y + dy;
            if (_quietMode)
            {
                // 精简模式：搬移静默执行（仅打印移动日志，不打印入队结果）
                _kernel.RemoveElement(c.X, c.Y, "Character", 1);
                _kernel.AddElement(nx, ny, "Character", 1);
            }
            else
            {
                System.Console.WriteLine(_kernel.RemoveElement(c.X, c.Y, "Character", 1));
                System.Console.WriteLine(_kernel.AddElement(nx, ny, "Character", 1));
            }
            c.X = nx;
            c.Y = ny;
            return true;
        }

        /// <summary>单顾客本帧移动记录（起点 → 目标）。</summary>
        private class CustomerMove
        {
            public string Id;
            public int FromX, FromY, ToX, ToY;
        }

        /// <summary>帧移动图：逐格标注起点到目标的完整路径（每格箭头指向下一格），终点用顾客标识符标注下一帧位置；· 无顾客。</summary>
        private static void PrintMovementMap(List<CustomerMove> moves)
        {
            // 网页模式：地图绘制由前端 3D 渲染替代，日志区只保留操作反馈
            if (_webMode) { return; }
            if (moves == null || moves.Count == 0) { return; }
            int w = _kernel.Width;
            int h = _kernel.Height;
            char[,] grid = new char[h, w];
            string[,] gridOwner = new string[h, w];  // 位置点归属标记（顾客 id 或产生器标记 GeneratorOwner；null 表示无归属）
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++) { grid[y, x] = '·'; }
            }
            // 第零遍：氛围产生器 ★ 先画（路径箭头与顾客标识符后写覆盖，即顾客到产生器格时覆盖产生器图样）
            var gens = _kernel.GetAllGenerators();
            if (gens.Success)
            {
                foreach (GeneratorConfig g in gens.Data)
                {
                    var pos = _kernel.GetGeneratorPosition(g.Id);
                    if (!pos.Success) { continue; }
                    int gx = pos.Data[0];
                    int gy = pos.Data[1];
                    if (gx < 0 || gx >= w || gy < 0 || gy >= h) { continue; }
                    grid[gy, gx] = '★';
                    gridOwner[gy, gx] = GeneratorOwner;
                }
            }
            // 第一遍：路径逐格画方向箭头（起点与中间格）
            foreach (CustomerMove mv in moves)
            {
                var path = LinePath(mv.FromX, mv.FromY, mv.ToX, mv.ToY);
                for (int i = 0; i < path.Count - 1; i++)
                {
                    grid[path[i].Item2, path[i].Item1] = DirArrow(path[i].Item1, path[i].Item2, path[i + 1].Item1, path[i + 1].Item2);
                }
            }
            // 第二遍：顾客标识符后画（位置标注优先于箭头；多顾客同格后画覆盖，保持既有规则）
            foreach (CustomerMove mv in moves)
            {
                grid[mv.ToY, mv.ToX] = GetMarker(mv.Id).Ch;
                gridOwner[mv.ToY, mv.ToX] = mv.Id;
            }
            System.Console.WriteLine("顾客移动图（★ 氛围产生器，逐格路径箭头→顾客标识符 下一帧位置，· 无顾客）：");
            for (int y = 0; y < h; y++)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("  ");
                ConsoleColor cur = ConsoleColor.Gray;
                for (int x = 0; x < w; x++)
                {
                    char ch = grid[y, x];
                    string owner = gridOwner[y, x];
                    ConsoleColor col = ConsoleColor.Gray;
                    if (owner != null) { col = owner == GeneratorOwner ? ConsoleColor.Yellow : GetMarker(owner).Color; }
                    if (col != cur) { sb.Append(AnsiColor.Fg(col)); cur = col; }  // 颜色切换才输出转义，行内同色不重复
                    // 本终端所有字符（标识符、箭头、·）均为 1 列：每格统一 1 字符 + 1 空格 = 2 列，保证列对齐
                    sb.Append(ch + " ");
                }
                sb.Append(AnsiColor.Reset);
                System.Console.WriteLine(sb.ToString());
            }
            foreach (CustomerMove mv in moves)
            {
                if (!_quietMode)
                {
                    // 图例：前缀同色同字符标识符，便于对照地图上的顾客位置
                    Marker m = GetMarker(mv.Id);
                    System.Console.WriteLine(AnsiColor.Fg(m.Color) + "  " + m.Ch + " " + AnsiColor.Reset
                        + mv.Id + ": (" + mv.FromX + "," + mv.FromY + ") → (" + mv.ToX + "," + mv.ToY + ")"
                        + (mv.FromX == mv.ToX && mv.FromY == mv.ToY ? "（原地）" : ""));
                }
            }
        }

        /// <summary>取顾客标识符；映射缺失时回退灰色实心大圆（不应发生，防御旧数据）。</summary>
        private static Marker GetMarker(string id)
        {
            Marker m;
            if (_customerMarkers.TryGetValue(id, out m)) { return m; }
            return new Marker('⬤', ConsoleColor.Gray);
        }

        /// <summary>由位移方向决定箭头字符：dx/dy 符号 → 八方向 Unicode 箭头；原地为 ●。</summary>
        private static char ArrowOf(CustomerMove mv)
        {
            return DirArrow(mv.FromX, mv.FromY, mv.ToX, mv.ToY);
        }

        /// <summary>相邻两格 (x0,y0)→(x1,y1) 的方向箭头字符（→←↑↓ 为 1 列、斜向箭头与 ● 为 2 列，输出时手动补空格对齐）；原地为 ●。</summary>
        private static char DirArrow(int x0, int y0, int x1, int y1)
        {
            int dx = Math.Sign(x1 - x0);
            int dy = Math.Sign(y1 - y0);
            if (dx == 0 && dy == 0) { return '●'; }
            if (dx == 0) { return dy < 0 ? '↑' : '↓'; }
            if (dy == 0) { return dx < 0 ? '←' : '→'; }
            if (dx > 0 && dy < 0) { return '↗'; }
            if (dx > 0 && dy > 0) { return '↘'; }
            if (dx < 0 && dy < 0) { return '↖'; }
            return '↙';
        }

        /// <summary>Bresenham 直线逐格路径（含起点与终点）。</summary>
        private static List<Tuple<int, int>> LinePath(int x0, int y0, int x1, int y1)
        {
            var pts = new List<Tuple<int, int>>();
            int dx = Math.Abs(x1 - x0);
            int dy = Math.Abs(y1 - y0);
            int sx = x0 < x1 ? 1 : -1;
            int sy = y0 < y1 ? 1 : -1;
            int err = dx - dy;
            int x = x0;
            int y = y0;
            while (true)
            {
                pts.Add(Tuple.Create(x, y));
                if (x == x1 && y == y1) { break; }
                int e2 = 2 * err;
                if (e2 > -dy) { err -= dy; x += sx; }
                if (e2 < dx) { err += dx; y += sy; }
            }
            return pts;
        }

        private static void PrintPending()
        {
            var pending = _kernel.GetPendingChanges();
            if (pending.Count == 0) { System.Console.WriteLine("  （无待定变更）"); return; }
            foreach (ChangeRecord c in pending) { System.Console.WriteLine("  " + c); }
        }

        // ==================== 顾客（控制台层，独立持久化） ====================

        private static bool CustomerCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: cust <add|list|remove|move|recycle|place|pool> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "add": return CustomerAdd(parts);
                case "list": return CustomerList();
                case "remove": return CustomerRemove(parts);
                case "move": return CustomerMoveTo(parts);
                case "recycle": return CustomerRecycle(parts);
                case "place": return CustomerPlace(parts);
                case "pool": return CustomerPoolList();
                default:
                    System.Console.WriteLine("[未知子命令] cust " + sub);
                    return true;
            }
        }

        /// <summary>cust add &lt;x&gt; &lt;y&gt; [radius] &lt;向量&gt; [stall &lt;n&gt;]：添加顾客，半径可选默认 5，停滞帧数可选默认 1，id 自动编号。</summary>
        private static bool CustomerAdd(string[] parts)
        {
            string usage = "cust add <x> <y> [radius] <维度:值[,维度:值...]> [stall <n>]（半径可选默认5，停滞帧数可选默认1）";
            if (parts.Length < 5)
            {
                System.Console.WriteLine("用法: " + usage);
                return true;
            }
            int x = ParseInt(parts[2], usage);
            int y = ParseInt(parts[3], usage);
            int radius = 5;
            int vectorIndex = 4;
            int r;
            if (parts.Length >= 6 && int.TryParse(parts[4], out r)) { radius = r; vectorIndex = 5; }
            Dictionary<string, float> vector = ParseVector(parts[vectorIndex]);
            // 尾随可选参数: stall <n>（到达目标后的停滞帧数，判定帧 = 停滞第 1 帧）
            int? stall = null;
            if (parts.Length > vectorIndex + 1)
            {
                if (parts.Length < vectorIndex + 3 || parts[vectorIndex + 1] != "stall")
                {
                    System.Console.WriteLine("[错误] 无法识别的尾随参数，用法: " + usage);
                    return true;
                }
                stall = ParseInt(parts[vectorIndex + 2], usage);
                if (stall < 1)
                {
                    System.Console.WriteLine("[错误] 停滞帧数必须 >= 1");
                    return true;
                }
            }
            var dims = _kernel.GetRawAtmosphereMap();
            if (dims.Success)
            {
                foreach (string key in vector.Keys)
                {
                    if (!dims.Data.ContainsKey(key))
                    {
                        System.Console.WriteLine("[错误] 顾客向量包含未注册维度: " + key);
                        return true;
                    }
                }
            }
            string id = NextCustomerId();
            _customers.Add(new Customer
            {
                Id = id, X = x, Y = y, InitX = x, InitY = y, Radius = radius, Vector = vector,
                InitVector = new Dictionary<string, float>(vector),  // 深拷贝快照，reset 回退用
                StallFrames = stall
            });
            // 新顾客追加分配移动图标识符（组合池按加载顺序取用，会话内稳定）
            _customerMarkers[id] = MarkerPool[(_customers.Count - 1) % MarkerPool.Length];
            SaveCustomers();
            System.Console.WriteLine("[OK] 顾客 " + id + " 已添加：(" + x + "," + y + ") 半径" + radius);
            // 顾客所在格子记作拥有 1 个角色元素（入队，随下帧提交）
            System.Console.WriteLine(_kernel.AddElement(x, y, "Character", 1));
            return true;
        }

        private static bool CustomerList()
        {
            if (_customers.Count == 0) { System.Console.WriteLine("  （无顾客）"); return true; }
            foreach (Customer c in _customers)
            {
                var sb = new System.Text.StringBuilder();
                foreach (KeyValuePair<string, float> kv in c.Vector) { sb.Append(kv.Key + ":" + kv.Value + " "); }
                string init = "无快照";
                if (c.InitVector != null)
                {
                    var sb2 = new System.Text.StringBuilder();
                    foreach (KeyValuePair<string, float> kv in c.InitVector) { sb2.Append(kv.Key + ":" + kv.Value + " "); }
                    init = sb2.ToString().Trim();
                }
                System.Console.WriteLine("  " + c.Id + " @(" + c.X + "," + c.Y + ") 半径" + c.Radius
                    + " R{ " + sb.ToString().Trim() + " } 初始R{ " + init + " }"
                    + " 停滞" + (c.StallFrames ?? 1) + "帧"
                    + (c.InteractionId != null
                        ? " 交互中(" + c.InteractionId + " 方案[" + ((c.InteractionSchemeIndex ?? 0) + 1) + "] 剩余" + c.InteractionRemaining + "帧)"
                        : ""));
            }
            return true;
        }

        private static bool CustomerRemove(string[] parts)
        {
            if (parts.Length != 3)
            {
                System.Console.WriteLine("用法: cust remove <id>");
                return true;
            }
            Customer target = null;
            foreach (Customer c in _customers) { if (c.Id == parts[2]) { target = c; break; } }
            if (target == null) { System.Console.WriteLine("[错误] 顾客不存在: " + parts[2]); return true; }
            _customers.Remove(target);
            _customerMarkers.Remove(parts[2]);
            // 与 CustomerAdd 对称：移除顾客所在格的 1 个角色元素（入队，随命令提交），保证热力图/元素层同步减
            System.Console.WriteLine(_kernel.RemoveElement(target.X, target.Y, "Character", 1));
            SaveCustomers();
            System.Console.WriteLine("[OK] 顾客 " + parts[2] + " 已移除");
            return true;
        }

        /// <summary>回收顾客到回收池（cust recycle &lt;id&gt;）：从地图移入回收池（与 cust place 对称），清空运行时状态
        /// （交互/移动目标/停滞），Character 元素移除；保留 Id/半径/向量/初始位置供 cust place 放回。</summary>
        private static bool CustomerRecycle(string[] parts)
        {
            if (parts.Length != 3)
            {
                System.Console.WriteLine("用法: cust recycle <id>");
                return true;
            }
            Customer target = null;
            foreach (Customer c in _customers) { if (c.Id == parts[2]) { target = c; break; } }
            if (target == null) { System.Console.WriteLine("[错误] 顾客不存在: " + parts[2]); return true; }
            _customers.Remove(target);
            _customerMarkers.Remove(parts[2]);
            // 运行时状态随回收丢弃（交互未完成不结算，与重置语义一致）；配置（Id/半径/向量/初始位置）保留
            target.TargetX = null; target.TargetY = null;
            target.InteractionId = null;
            target.InteractionSchemeIndex = null;
            target.InteractionRemaining = null;
            target.PendingStall = null;
            _customerPool.Add(target);
            // Character 元素移除（与 CustomerRemove 对称），保证拥挤热力图/元素层同步减
            System.Console.WriteLine(_kernel.RemoveElement(target.X, target.Y, "Character", 1));
            SaveCustomers();
            System.Console.WriteLine("[OK] 顾客 " + parts[2] + " 已回收（cust pool 查看，cust place 放回地图）");
            return true;
        }

        /// <summary>瞬移顾客并更新默认位置（cust move &lt;id&gt; &lt;x&gt; &lt;y&gt;）：直接改当前坐标与初始坐标，
        /// 不走移动逻辑（无 Target、无 Moves 动画）；保留 Id/外观标识符/向量；Character 元素从原格迁移到新格。</summary>
        private static bool CustomerMoveTo(string[] parts)
        {
            string usage = "cust move <id> <x> <y>";
            if (parts.Length != 5)
            {
                System.Console.WriteLine("用法: " + usage);
                return true;
            }
            Customer target = null;
            foreach (Customer c in _customers) { if (c.Id == parts[2]) { target = c; break; } }
            if (target == null) { System.Console.WriteLine("[错误] 顾客不存在: " + parts[2]); return true; }
            int x = ParseInt(parts[3], usage);
            int y = ParseInt(parts[4], usage);
            if (x < 0 || x >= _kernel.Width || y < 0 || y >= _kernel.Height) { System.Console.WriteLine("[错误] 坐标越界: (" + x + "," + y + ")"); return true; }
            int ox = target.X, oy = target.Y;
            // 瞬移：当前坐标 + 默认位置（reset 恢复版面时回此位置）一并更新；清除进行中的移动目标
            target.X = x; target.Y = y;
            target.InitX = x; target.InitY = y;
            target.TargetX = null; target.TargetY = null;
            // Character 元素迁移（与 add/remove 的对称计数一致，保证拥挤热力图/元素层同步）
            System.Console.WriteLine(_kernel.RemoveElement(ox, oy, "Character", 1));
            System.Console.WriteLine(_kernel.AddElement(x, y, "Character", 1));
            SaveCustomers();
            System.Console.WriteLine("[OK] 顾客 " + parts[2] + " 已瞬移至 (" + x + "," + y + ")，默认位置已更新");
            return true;
        }

        /// <summary>从回收池放回地图（cust place &lt;id&gt; [x] [y]）：坐标省略时回初始位置（Init 缺失回退原坐标）；
        /// 保留 Id/半径/向量/停滞配置，重新分配移动图标识符；Character 元素入队随下帧提交。</summary>
        private static bool CustomerPlace(string[] parts)
        {
            string usage = "cust place <id> [x] [y]（坐标省略时回初始位置）";
            if (parts.Length < 3 || parts.Length > 5)
            {
                System.Console.WriteLine("用法: " + usage);
                return true;
            }
            Customer target = null;
            foreach (Customer c in _customerPool) { if (c.Id == parts[2]) { target = c; break; } }
            if (target == null) { System.Console.WriteLine("[错误] 顾客不在回收池: " + parts[2] + "（cust pool 查看）"); return true; }
            int x, y;
            if (parts.Length >= 5)
            {
                x = ParseInt(parts[3], usage);
                y = ParseInt(parts[4], usage);
            }
            else
            {
                x = target.InitX ?? target.X;
                y = target.InitY ?? target.Y;
            }
            if (x < 0 || x >= _kernel.Width || y < 0 || y >= _kernel.Height) { System.Console.WriteLine("[错误] 坐标越界: (" + x + "," + y + ")"); return true; }
            _customerPool.Remove(target);
            // 运行时状态清空（交互/目标随放置重置，随帧重新决策）；位置覆盖为放置坐标
            target.X = x; target.Y = y;
            target.TargetX = null; target.TargetY = null;
            target.InteractionId = null;
            target.InteractionSchemeIndex = null;
            target.InteractionRemaining = null;
            target.PendingStall = null;
            _customers.Add(target);
            _customerMarkers[target.Id] = MarkerPool[(_customers.Count - 1) % MarkerPool.Length];
            SaveCustomers();
            System.Console.WriteLine("[OK] 顾客 " + target.Id + " 已从回收池放回 (" + x + "," + y + ")");
            // 角色元素入队（与 CustomerAdd 对称），随下帧提交
            System.Console.WriteLine(_kernel.AddElement(x, y, "Character", 1));
            return true;
        }

        /// <summary>列出回收池顾客（mapsize 回收，cust place 放回地图）。</summary>
        private static bool CustomerPoolList()
        {
            if (_customerPool.Count == 0) { System.Console.WriteLine("  （回收池空）"); return true; }
            foreach (Customer c in _customerPool)
            {
                var sb = new System.Text.StringBuilder();
                foreach (KeyValuePair<string, float> kv in c.Vector) { sb.Append(kv.Key + ":" + kv.Value + " "); }
                System.Console.WriteLine("  " + c.Id + " @(初始" + (c.InitX ?? c.X) + "," + (c.InitY ?? c.Y) + ") 半径" + c.Radius
                    + " R{ " + sb.ToString().Trim() + " } 停滞" + (c.StallFrames ?? 1) + "帧");
            }
            return true;
        }

        /// <summary>自动编号：现有 C 编号最大值 +1，删除后不重复；回收池中的顾客也占用编号（放回后仍须全局唯一）。</summary>
        private static string NextCustomerId()
        {
            int max = 0;
            foreach (Customer c in _customers)
            {
                int n;
                if (c.Id.StartsWith("C") && int.TryParse(c.Id.Substring(1), out n) && n > max) { max = n; }
            }
            // 回收池顾客 id 同样占用编号，避免 cust add 与池中顾客重名（cust place 按 id 精确匹配）
            foreach (Customer c in _customerPool)
            {
                int n;
                if (c.Id.StartsWith("C") && int.TryParse(c.Id.Substring(1), out n) && n > max) { max = n; }
            }
            return "C" + (max + 1);
        }

        private static void LoadCustomers()
        {
            _customers = new List<Customer>();
            _earnings = new Dictionary<string, double>();
                        if (!File.Exists(_customersPath)) { return; }
            try
            {
                string text = ReadJsonText(_customersPath);
                if (text.TrimStart().StartsWith("["))
                {
                    // 旧版纯顾客数组：无全局统计，营业额从 0 开始
                    _customers = JsonConvert.DeserializeObject<List<Customer>>(text);
                }
                else
                {
                    CustomersFile file = JsonConvert.DeserializeObject<CustomersFile>(text);
                    if (file != null)
                    {
                        // 收益字典：新版优先；旧版 Turnover 字段自动迁移为"营业额"键（与关卡方案 reward 中文键名一致，首次保存后改写为新格式）
                        if (file.Earnings != null)
                        {
                            _earnings = file.Earnings;
                        }
                        else if (file.Turnover > 0)
                        {
                            _earnings["营业额"] = file.Turnover;
                        }
                        _customers = file.Customers;
                    }
                }
            }
            catch (Exception e)
            {
                System.Console.WriteLine("[警告] customers.json 解析失败，忽略: " + e.Message);
            }
            if (_customers == null) { _customers = new List<Customer>(); }
            // 旧数据兼容：缺失初始位置/初始向量时以当前值补记（快照与 Vector 分离，避免后续修改互相影响）
            foreach (Customer c in _customers)
            {
                if (c.InitX == null || c.InitY == null) { c.InitX = c.X; c.InitY = c.Y; }
                if (c.InitVector == null && c.Vector != null) { c.InitVector = new Dictionary<string, float>(c.Vector); }
                // 停滞判定为运行时状态，不随重启恢复（旧数据残留防御）
                c.PendingStall = null;
            }
            // 移动图标识符：每次加载时按顾客顺序重新分配（不持久化，重启后重新连接）
            _customerMarkers = new Dictionary<string, Marker>();
            for (int i = 0; i < _customers.Count; i++)
            {
                _customerMarkers[_customers[i].Id] = MarkerPool[i % MarkerPool.Length];
            }
        }

        /// <summary>
        /// 顾客角色元素对齐：每个顾客脚下恰好 1 个 Character（缺则补、多则削、无顾客格残留清除）。
        /// Character 为顾客专属元素，不占元素池额度（elem place/take 例外放行），入队后随下帧提交。
        /// </summary>
        private static void AlignCustomerElements()
        {
            // 目标：每格 = 该格顾客数（每个顾客脚下 1 个 Character，多人同格叠加计数）
            var need = new Dictionary<string, int>();
            foreach (Customer c in _customers)
            {
                string k = c.X + "," + c.Y;
                int n;
                need.TryGetValue(k, out n);
                need[k] = n + 1;
            }
            // 现状：全图 Character 分布（key = "x,y"）
            var cur = new Dictionary<string, int>();
            var all = _kernel.GetCellElements();
            if (all.Success)
            {
                foreach (KeyValuePair<string, Dictionary<string, int>> cell in all.Data)
                {
                    int v;
                    if (cell.Value.TryGetValue("Character", out v) && v > 0) { cur[cell.Key] = v; }
                }
            }
            // 差值对齐：多削少补（入队，随下帧提交）
            foreach (KeyValuePair<string, int> kv in cur)
            {
                string[] xy = kv.Key.Split(',');
                int x = int.Parse(xy[0]);
                int y = int.Parse(xy[1]);
                int target;
                need.TryGetValue(kv.Key, out target);
                if (kv.Value > target)
                {
                    System.Console.WriteLine(_kernel.RemoveElement(x, y, "Character", kv.Value - target));
                }
                else if (kv.Value < target)
                {
                    System.Console.WriteLine(_kernel.AddElement(x, y, "Character", target - kv.Value));
                }
            }
            // 有顾客但全图无 Character 的格：直接补足
            foreach (KeyValuePair<string, int> kv in need)
            {
                if (cur.ContainsKey(kv.Key)) { continue; }
                string[] xy = kv.Key.Split(',');
                System.Console.WriteLine(_kernel.AddElement(int.Parse(xy[0]), int.Parse(xy[1]), "Character", kv.Value));
            }
        }

        /// <summary>顾客实体变更即写（覆盖）：全局统计（累计营业额）与顾客列表一并落盘，保证退出后重启可恢复。</summary>
        private static void SaveCustomers()
        {
            // 收益字典整体落盘；Turnover 同步写出（取"营业额"键，缺失时兑底旧英文键）保持旧字段与字典一致，兼容旧版读取
            double legacyTurnover;
            if (!_earnings.TryGetValue("营业额", out legacyTurnover)) { _earnings.TryGetValue("turnover", out legacyTurnover); }
            var file = new CustomersFile { Earnings = _earnings, Turnover = legacyTurnover, Customers = _customers };
            if (_sessionActive)
            {
                // 会话中：顾客与营业额随会话落盘（重启恢复依据），编辑态 data/customers.json 保持会话前快照
                File.WriteAllText(_sessionCustomersPath, JsonConvert.SerializeObject(file, Formatting.Indented));
            }
            else
            {
                                File.WriteAllText(_customersPath, JsonConvert.SerializeObject(file, Formatting.Indented));
            }
        }

        // ==================== 预设段（日志最早一段，reset 保留自动重放） ====================

        private const string PresetMarker = "#PRESET_END#";

        private static bool PresetCommand(string[] parts)
        {
            if (parts.Length < 2 || parts[1].ToLowerInvariant() != "mark")
            {
                System.Console.WriteLine("用法: preset mark（将当前全部日志标注为预设段，reset 时保留并自动重放）");
                return true;
            }
            if (!File.Exists(_store.LogPath))
            {
                System.Console.WriteLine("[错误] 日志文件不存在，无法标记预设段");
                return true;
            }
            string[] lines = File.ReadAllLines(_store.LogPath);
            int marker = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("#")) { marker = i; break; }
            }
            if (marker >= 0)
            {
                // 已有标记：移除原标记并把标记移到日志末尾，动态段并入预设段（reset 时一并保留重放）
                var kept = new List<string>(lines.Length);
                for (int i = 0; i < lines.Length; i++)
                {
                    if (i != marker) { kept.Add(lines[i]); }
                }
                kept.Add(PresetMarker);
                File.WriteAllLines(_store.LogPath, kept);
                System.Console.WriteLine("[preset] 已移动预设段标记到末尾：原预设段 " + marker + " 行 + 动态段 "
                    + (lines.Length - marker - 1) + " 行已并入预设段（reset 时一并保留重放）");
                return true;
            }
            File.AppendAllText(_store.LogPath, PresetMarker + Environment.NewLine);
            System.Console.WriteLine("[preset] 已将当前 " + lines.Length + " 行日志标注为预设段，后续帧提交追加为动态段");
            return true;
        }

        /// <summary>日志文件内预设段行数（无标记返回 0）。</summary>
        private static int CountPresetLines()
        {
            if (!File.Exists(_store.LogPath)) { return 0; }
            string[] lines = File.ReadAllLines(_store.LogPath);
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("#")) { return i; }
            }
            return 0;
        }

        // ==================== 演示 ====================

        /// <summary>老色批演示（幂等）：搭建舞台(2,2)+吧台(4,4) → 推进帧 → 计算移动目标。</summary>
        private static bool Demo()
        {
            if (_kernel.GetElementCount(2, 2, "Dancer").Data == 0)
            {
                System.Console.WriteLine("  [demo] 搭建场景：舞台(2,2) + 吧台(4,4)");
                System.Console.WriteLine(_kernel.PlaceGenerator("舞台", 2, 2));
                System.Console.WriteLine(_kernel.PlaceGenerator("吧台", 4, 4));
                System.Console.WriteLine(_kernel.AddElement(2, 2, "Dancer", 2));
                System.Console.WriteLine(_kernel.AddElement(2, 2, "Character", 1));
                System.Console.WriteLine(_kernel.AddElement(4, 4, "Customer", 1));
                System.Console.WriteLine(_kernel.AddElement(4, 4, "Character", 1));
            }
            else
            {
                System.Console.WriteLine("  [demo] 场景已存在（上次运行恢复），跳过搭建");
            }
            AdvanceFrameAndMoveCustomers();
            var r = new Dictionary<string, float> { { "情色", 10f }, { "纵饮", 2f }, { "拥挤", -5f } };
            PrintMap("顾客倾向图 R{情色:10, 纵饮:2, 拥挤:-5}", _kernel.GetTendencyMap(r).Data);
            // 默认搜索半径 5：覆盖 (3,3) 周围 11×11 范围
            PrintMoveResult(3, 3, 5, _kernel.ComputeMoveTarget(3, 3, 5, r));
            return true;
        }

        // ==================== 随机测试 ====================

        /// <summary>随机元素池（randtest 演示用）。</summary>
        private static readonly string[] RandomElements = new string[] { "Dancer", "Customer", "Character", "Beer", "Waiter" };

        private static readonly Random _random = new Random();

        /// <summary>
        /// 一键随机测试：随机产生器（维度取自已注册表，不新增）+ 随机地格元素 + 随机顾客向量，
        /// 推进帧后打印倾向图并计算移动目标，可重复执行（产生器与元素随帧提交累积）。
        /// </summary>
        private static bool RandomTest()
        {
            var dims = _kernel.GetRawAtmosphereMap();
            if (!dims.Success || dims.Data.Count == 0)
            {
                System.Console.WriteLine("[错误] 无已注册维度，请先推进一帧（frame）");
                return true;
            }
            string[] dimNames = new List<string>(dims.Data.Keys).ToArray();
            System.Console.WriteLine("  [randtest] 已注册维度: " + string.Join(", ", dimNames));

            // 1. 随机产生器 1~3 个：随机 id/range/规则（元素·已注册维度·权重）
            int genCount = _random.Next(1, 4);
            for (int i = 0; i < genCount; i++)
            {
                string id = "随机发生器" + _random.Next(1000, 9999);
                int range = _random.Next(1, 3);
                var rules = new List<GeneratorRule>();
                int ruleCount = _random.Next(1, 4);
                for (int j = 0; j < ruleCount; j++)
                {
                    rules.Add(new GeneratorRule
                    {
                        Element = RandomElements[_random.Next(RandomElements.Length)],
                        Dimension = dimNames[_random.Next(dimNames.Length)],
                        Weight = _random.Next(1, 6)
                    });
                }
                var reg = _kernel.RegisterGenerator(new GeneratorConfig { Id = id, Range = range, Rules = rules });
                if (!reg.Success) { System.Console.WriteLine("  [产生器] " + reg); continue; }
                int px = _random.Next(_kernel.Width);
                int py = _random.Next(_kernel.Height);
                System.Console.WriteLine(_kernel.PlaceGenerator(id, px, py));
                System.Console.WriteLine("  [产生器] " + id + " range=" + range + " @(" + px + "," + py + ")");
                foreach (GeneratorRule rule in rules)
                {
                    System.Console.WriteLine("      " + rule.Element + " → " + rule.Dimension + " ×" + rule.Weight);
                }
            }

            // 2. 随机地格元素 3~6 个：随机位置/类型/数量
            int elemCount = _random.Next(3, 7);
            for (int i = 0; i < elemCount; i++)
            {
                int x = _random.Next(_kernel.Width);
                int y = _random.Next(_kernel.Height);
                string element = RandomElements[_random.Next(RandomElements.Length)];
                int count = _random.Next(1, 4);
                var result = _kernel.AddElement(x, y, element, count);
                System.Console.WriteLine("  [元素] (" + x + "," + y + ") " + element + " ×" + count
                    + (result.Success ? "（已入队）" : result.Message));
            }

            // 3. 推进帧：提交随机变更，生成氛围图，并移动全部顾客
            AdvanceFrameAndMoveCustomers();

            // 4. 随机顾客：仅使用已注册维度，值随机 -5~10 且至少一个非零
            var vector = new Dictionary<string, float>();
            bool allZero = true;
            foreach (string dim in dimNames)
            {
                float v = _random.Next(-5, 11);
                vector[dim] = v;
                if (v != 0) { allZero = false; }
            }
            if (allZero) { vector[dimNames[_random.Next(dimNames.Length)]] = 1f; }

            var vecText = new System.Text.StringBuilder();
            foreach (KeyValuePair<string, float> kv in vector) { vecText.Append(kv.Key + ":" + kv.Value + " "); }
            int cx = _random.Next(_kernel.Width);
            int cy = _random.Next(_kernel.Height);
            int radius = _random.Next(1, 3);
            System.Console.WriteLine("  [顾客] R{ " + vecText.ToString().Trim() + " } 从 (" + cx + "," + cy + ") 半径 " + radius + " 搜索");
            PrintMap("随机顾客倾向图", _kernel.GetTendencyMap(vector).Data);
            PrintMoveResult(cx, cy, radius, _kernel.ComputeMoveTarget(cx, cy, radius, vector));
            return true;
        }

        // ==================== 重置 ====================

        /// <summary>
        /// 重置：若当前处于关卡会话（已 level load）则重新加载该关卡文件恢复关卡预设（维度/地图/产生器/预放置/顾客初始组/营业额）；
        /// 否则清空全部变更日志（log.jsonl）并重新加载：内核恢复为 config.json 初始配置，
        /// 未提交的待定变更一并丢弃（事务式模型，未提交不落盘）。
        /// </summary>
        private static bool Reset()
        {
            // play 模式重置（单元 7）：仅顾客恢复初始位置/向量 + 收益字典清空 + 帧计数清零 + 角色元素对齐；
            // 不重载关卡、不动产生器/元素/池（游玩放置内容保留，黑名单语义不变）；edit 重置走原有恢复分支
            if (_mode == "play")
            {
                foreach (Customer c in _customers)
                {
                    if (c.InitX != null && c.InitY != null)
                    {
                        c.X = (int)c.InitX;
                        c.Y = (int)c.InitY;
                    }
                    if (c.InitVector != null) { c.Vector = new Dictionary<string, float>(c.InitVector); }
                    c.TargetX = null;
                    c.TargetY = null;
                    // 进行中的交互随重置丢弃（未完成 = 未获得收益，与完成时结算语义一致）
                    c.InteractionId = null;
                    c.InteractionSchemeIndex = null;
                    c.InteractionRemaining = null;
                    c.PendingStall = null;
                }
                // 收益字典与帧计数随重置清零：经营模拟从零开始（产生器/元素/池保持不变）
                _earnings.Clear();
                _frameCount = 0;
                SaveCustomers();
                AlignCustomerElements();
                System.Console.WriteLine("[重置] play 模式：顾客 " + _customers.Count + " 个已恢复初始位置，收益与帧计数清零（产生器/元素/池保持不变）");
                return true;
            }
            // 关卡会话：恢复到该关卡的预设（重新加载关卡文件 = 恢复关卡初始状态，营业额与帧计数清零）
            if (_levelName != null)
            {
                string lpath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "levels", _levelName + ".json");
                if (File.Exists(lpath))
                {
                    LevelLoad(new string[] { "level", "load", _levelName });
                    System.Console.WriteLine("[重置] 已恢复到关卡预设: " + _levelName + "（营业额与帧计数清零，可重新游玩/继续编辑）");
                    return true;
                }
                // 关卡文件已被删除：降级为初始配置恢复，并解绑当前关卡名（会话随关卡作废）
                System.Console.WriteLine("[重置] 关卡文件不存在（" + _levelName + "），降级为初始配置恢复");
                _currentLevel = null;
                _levelName = null;
                ClearSession();
            }
            if (File.Exists(_store.LogPath))
            {
                string[] lines = File.ReadAllLines(_store.LogPath);
                int marker = -1;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].TrimStart().StartsWith("#")) { marker = i; break; }
                }
                if (marker >= 0)
                {
                    // 保留预设段（标记行及之前），删除动态段
                    string[] kept = new string[marker + 1];
                    Array.Copy(lines, kept, marker + 1);
                    File.WriteAllLines(_store.LogPath, kept);
                    System.Console.WriteLine("[重置] 保留预设段 " + marker + " 行日志，动态段已清空");
                }
                else
                {
                    File.Delete(_store.LogPath);
                    System.Console.WriteLine("[重置] 变更日志已清空（无预设段）");
                }
            }
            var load = _store.Load();
            if (!load.Success)
            {
                System.Console.WriteLine("[错误] 重置失败: " + load.Message);
                return true;
            }
            _kernel = load.Data;
            // 人物恢复到初始位置与初始倾向向量，并清空移动目标，与重置后的角色元素保持一致；对齐入队随下帧提交
            foreach (Customer c in _customers)
            {
                if (c.InitX != null && c.InitY != null)
                {
                    c.X = (int)c.InitX;
                    c.Y = (int)c.InitY;
                }
                if (c.InitVector != null) { c.Vector = new Dictionary<string, float>(c.InitVector); }
                c.TargetX = null;
                c.TargetY = null;
                // 进行中的交互随重置丢弃（未完成 = 未获得收益，与完成时结算语义一致）
                c.InteractionId = null;
                c.InteractionSchemeIndex = null;
                c.InteractionRemaining = null;
                c.PendingStall = null;
            }
            // 收益字典随重置清空：经营模拟从零开始（与动态段清空语义一致）
            _earnings.Clear();
            // 元素池随重置清空：非关卡会话无池概念（关卡分支由 LevelLoad 按关卡文件重新初始化）
            _elementPool.Clear();
            // 顾客回收池随重置清空：回收池是运行态编辑资产（mapsize 回收），恢复初始配置后一并丢弃
            _customerPool.Clear();
            SaveCustomers();
            AlignCustomerElements();
            var dims = _kernel.GetRawAtmosphereMap();
            var gens = _kernel.GetAllGenerators();
            System.Console.WriteLine("[重置] 内核恢复初始配置：维度 " + dims.Data.Count
                + " 个，产生器 " + (gens.Success ? gens.Data.Count.ToString() : "?") + " 个（config.json 不变）");
            System.Console.WriteLine("[重置] 顾客 " + _customers.Count + " 个已恢复初始位置");
            System.Console.WriteLine("[重置] 营业额已清零");
            System.Console.WriteLine("[重置] 元素池已清空（非关卡会话）");
            System.Console.WriteLine("[重置] 顾客回收池已清空（非关卡会话）");
            System.Console.WriteLine("[重置] 预设段 " + CountPresetLines() + " 行（每次恢复自动重放同一套预设指令）");
            return true;
        }

        // ==================== 地图大小（mapsize） ====================

        /// <summary>当前模式对应的元素池：edit = 编辑库存（_inventory，持久化 data/inventory.json）；play = 关卡元素池（_elementPool，内存态）。</summary>
        private static Dictionary<string, int> ActivePool()
        {
            return _mode == "play" ? _elementPool : _inventory;
        }

        /// <summary>修改地图大小（编辑模式）：板上元素回收进库存、顾客移入回收池（产生器注册保留、维度与核保留），供重新放置；旧尺寸变更日志一并清空。</summary>
        private static bool MapSizeCommand(string[] parts)
        {
            if (parts.Length != 3)
            {
                System.Console.WriteLine("用法: mapsize <宽> <高>（板上元素回收进库存、顾客移入回收池，供重新放置）");
                return true;
            }
            string usage = "mapsize <宽> <高>";
            int w = ParseInt(parts[1], usage);
            int h = ParseInt(parts[2], usage);
            // 板上元素先回收进库存（ResizeMap 清板后无法再读取）：池 = 地图总量 + 库存量，与 level save 语义一致
            var elems = _kernel.GetCellElements();
            if (elems.Success)
            {
                foreach (KeyValuePair<string, Dictionary<string, int>> cell in elems.Data)
                {
                    foreach (KeyValuePair<string, int> kv in cell.Value)
                    {
                        int t;
                        _inventory.TryGetValue(kv.Key, out t);
                        _inventory[kv.Key] = t + kv.Value;
                    }
                }
                SaveInventory();
            }
            var r = _kernel.ResizeMap(w, h);
            System.Console.WriteLine(r);
            if (!r.Success) { return true; }
            // 顾客移入回收池（保留完整配置供 cust place 放回），不再直接丢弃
            int custCount = _customers.Count;
            foreach (Customer c in _customers) { _customerPool.Add(c); }
            _customers.Clear();
            _customerMarkers.Clear();
            SaveCustomers();
            // 元素池随地图重定义清空（旧关卡剩余池失去意义；库存保留供 elem place 重新放置）
            _elementPool.Clear();
            if (File.Exists(_store.LogPath)) { File.Delete(_store.LogPath); }
            System.Console.WriteLine("[地图] 产生器注册 " + _kernel.GetAllGenerators().Data.Count + " 个已保留（位置清除，gen place 重新放置）");
            System.Console.WriteLine("[地图] 顾客 " + custCount + " 个已移入回收池（cust pool 查看，cust place 放回）");
            System.Console.WriteLine("[地图] 板上元素已回收进库存（elem pool 查看，elem place 放回）");
            System.Console.WriteLine("[地图] 旧尺寸变更日志已清空（新布局请重新 preset mark / level save）");
            return true;
        }

        // ==================== 模式（mode）：编辑/游玩双模式 ====================

        /// <summary>当前运行模式：edit = 编辑模式（默认，可自由编辑 + level save）；play = 游玩模式（仅关卡加载与元素/产生器放置）。</summary>
        private static string _mode = "edit";

        /// <summary>模式命令：mode（查询）/ mode play / mode edit。切换仅改变权限，不重建内核。</summary>
        private static bool ModeCommand(string[] parts)
        {
            if (parts.Length == 1)
            {
                System.Console.WriteLine("[模式] 当前: " + _mode + "（mode play|edit 切换）");
                return true;
            }
            string m = parts[1].ToLowerInvariant();
            if (m == "edit")
            {
                _currentLevel = null;   // 切回编辑模式解绑关卡（当前地图保留，可继续编辑/另存）
                _mode = "edit";
                UpdateSessionMetaMode();
                System.Console.WriteLine("[模式] 已切换为编辑模式（可自由编辑，level save 保存关卡）");
                return true;
            }
            if (m == "play")
            {
                _mode = "play";
                UpdateSessionMetaMode();
                System.Console.WriteLine("[模式] 已切换为游玩模式（level load 加载关卡；规则/方案/顾客/维度修改被拦截）");
                return true;
            }
            System.Console.WriteLine("[模式] 未知模式: " + parts[1] + "（mode play|edit）");
            return true;
        }

        /// <summary>游玩模式白名单：查询类 + 关卡加载 + 元素/产生器放置类 + 重置放行；配置/顾客/日志/库存/保存关卡类禁止
        /// （元素操作一律走 elem 扣池/回池，禁止裸 add/remove/set 绕过池语义；reset 走轻量重置：顾客恢复+收益/帧清零，不动布局）。</summary>
        private static bool PlayModeAllowed(string cmd, string[] parts)
        {
            switch (cmd)
            {
                case "mode": case "help": case "get":
                case "target": case "tendency": case "maps": case "frame": case "quiet":
                case "play": case "hist": case "pending":
                case "reset":
                    return true;
                case "gen":
                    if (parts.Length < 2) { return true; }   // 用法提示本身放行
                    return parts[1] == "place" || parts[1] == "unplace" || parts[1] == "list" || parts[1] == "get";
                case "elem":
                    if (parts.Length < 2) { return true; }   // 用法提示本身放行
                    return parts[1] == "place" || parts[1] == "take" || parts[1] == "pool";
                case "level":
                    if (parts.Length < 2) { return true; }
                    return parts[1] == "list" || parts[1] == "load";
                default:
                    return false;   // add/remove/set/dim/cust/preset/inventory/level save 等编辑类全部拦截
            }
        }

        // ==================== 关卡（level） ====================

        /// <summary>关卡命令入口：保存（单元 1）；列表/加载（单元 2）。</summary>
        private static bool LevelCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: level <save|list|load> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            switch (sub)
            {
                case "save": return LevelSave(parts);
                case "list": return LevelList();
                case "load": return LevelLoad(parts);
                default:
                    System.Console.WriteLine("用法: level <save|list|load> ...");
                    return true;
            }
        }

        /// <summary>列出本地全部关卡（data/levels/*.json，不含扩展名，排序）——快照与 level list 共用。</summary>
        private static string[] ListLevels()
        {
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "levels");
            if (!Directory.Exists(dir)) { return new string[0]; }
            string[] files = Directory.GetFiles(dir, "*.json");
            var names = new List<string>();
            foreach (string f in files) { names.Add(Path.GetFileNameWithoutExtension(f)); }
            names.Sort();
            return names.ToArray();
        }

        /// <summary>列出本地全部关卡（data/levels/*.json，不含扩展名）。</summary>
        private static bool LevelList()
        {
            string[] names = ListLevels();
            if (names.Length == 0) { System.Console.WriteLine("[关卡] 暂无关卡（编辑模式 level save 生成）"); return true; }
            System.Console.WriteLine("[关卡] 共 " + names.Length + " 个关卡:");
            foreach (string n in names) { System.Console.WriteLine("    " + n); }
            return true;
        }

        // ==================== 会话目录（单元 5） ====================

        /// <summary>开始新会话：清空旧会话文件（log/customers），写 meta（关卡 ID + 当前模式），挂接帧提交 → 会话日志。</summary>
        private static void BeginSession(string levelName)
        {
            Directory.CreateDirectory(_sessionDir);
            if (File.Exists(_sessionLogPath)) { File.Delete(_sessionLogPath); }
            if (File.Exists(_sessionCustomersPath)) { File.Delete(_sessionCustomersPath); }
            File.WriteAllText(_sessionMetaPath, JsonConvert.SerializeObject(new SessionMeta { Level = levelName, Mode = _mode }, Formatting.Indented));
            _sessionActive = true;
            // 新内核无旧回调（旧内核已替换），直接挂接：帧提交变更追加写入会话日志
            _kernel.OnFrameCommitted += OnSessionFrameCommitted;
        }

        /// <summary>会话帧提交回调：变更批次追加 data/session/log.jsonl（同 log.jsonl 格式；产生器注册/交互方案不入会话，防御跳过）。</summary>
        private static void OnSessionFrameCommitted(List<ChangeRecord> committed)
        {
            if (!_sessionActive || committed == null || committed.Count == 0) { return; }
            lock (_sessionLock)
            {
                var records = new List<ChangeRecord>();
                foreach (ChangeRecord c in committed)
                {
                    if (c.Type == ChangeType.RegisterGenerator || c.Type == ChangeType.AddInteractionScheme) { continue; }
                    records.Add(c);
                }
                if (records.Count > 0)
                {
                    File.AppendAllText(_sessionLogPath, JsonConvert.SerializeObject(records, Formatting.None) + Environment.NewLine);
                }
            }
        }

        /// <summary>结束会话：摘除回调 + 清空会话目录（非关卡 reset / 会话作废时调用）。</summary>
        private static void ClearSession()
        {
            _sessionActive = false;
            if (_kernel != null) { _kernel.OnFrameCommitted -= OnSessionFrameCommitted; }
            if (Directory.Exists(_sessionDir))
            {
                try { Directory.Delete(_sessionDir, true); }
                catch (Exception e) { System.Console.WriteLine("[会话] 清理失败: " + e.Message); }
            }
        }

        /// <summary>同步 meta 中的会话模式（mode 切换时调用，重启按离开时的模式恢复）。</summary>
        private static void UpdateSessionMetaMode()
        {
            if (!_sessionActive || !File.Exists(_sessionMetaPath)) { return; }
            try
            {
                SessionMeta meta = JsonConvert.DeserializeObject<SessionMeta>(ReadJsonText(_sessionMetaPath));
                if (meta != null)
                {
                    meta.Mode = _mode;
                    File.WriteAllText(_sessionMetaPath, JsonConvert.SerializeObject(meta, Formatting.Indented));
                }
            }
            catch { }
        }

        /// <summary>会话变更回放后同步元素池/库存：AddElement 按数量扣池（place 语义）、RemoveElement 按数量回池（take 语义）。
        /// 双池同源（level load 后 = elements 全量），会话内放置/移除对两池一致扣回，恢复后编辑/游玩所见池一致。</summary>
        private static void SyncPoolFromChanges(List<ChangeRecord> frame)
        {
            foreach (ChangeRecord c in frame)
            {
                int v = Math.Max(1, c.Value);   // 数量防御：元素变更 value = 增减个数
                if (c.Type == ChangeType.AddElement)
                {
                    if (_elementPool.ContainsKey(c.Key)) { _elementPool[c.Key] -= v; }
                    if (_inventory.ContainsKey(c.Key)) { _inventory[c.Key] -= v; }
                }
                else if (c.Type == ChangeType.RemoveElement)
                {
                    if (_elementPool.ContainsKey(c.Key)) { _elementPool[c.Key] += v; }
                    else { _elementPool[c.Key] = v; }
                    if (_inventory.ContainsKey(c.Key)) { _inventory[c.Key] += v; }
                    else { _inventory[c.Key] = v; }
                }
            }
        }

        /// <summary>重启恢复会话：meta 存在 + 关卡文件存在 → 加载关卡 → 回放会话日志（同步元素池/库存）→ 恢复顾客与营业额 → 按 meta 模式恢复。</summary>
        private static void TryRestoreSession()
        {
            if (!File.Exists(_sessionMetaPath)) { return; }
            SessionMeta meta;
            try { meta = JsonConvert.DeserializeObject<SessionMeta>(ReadJsonText(_sessionMetaPath)); }
            catch (Exception e) { System.Console.WriteLine("[会话] meta 解析失败，会话作废: " + e.Message); ClearSession(); return; }
            if (meta == null || string.IsNullOrEmpty(meta.Level)) { ClearSession(); return; }
            string lpath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "levels", meta.Level + ".json");
            if (!File.Exists(lpath))
            {
                System.Console.WriteLine("[会话] 关卡缺失（" + meta.Level + "），会话作废");
                ClearSession();
                return;
            }
            // 先读会话日志与顾客快照（LevelLoad 内部 BeginSession 会清空会话文件）
            string[] logLines = File.Exists(_sessionLogPath) ? File.ReadAllLines(_sessionLogPath) : new string[0];
            CustomersFile sfile = null;
            if (File.Exists(_sessionCustomersPath))
            {
                try { sfile = JsonConvert.DeserializeObject<CustomersFile>(ReadJsonText(_sessionCustomersPath)); }
                catch (Exception e) { System.Console.WriteLine("[会话] customers 解析失败，按关卡初始组恢复: " + e.Message); }
            }
            // 先恢复模式（BeginSession 按 _mode 写 meta，避免被覆盖为 edit）
            _mode = meta.Mode == "play" ? "play" : "edit";
            // 加载关卡：重建内核/顾客初始组/元素池（= elements 全量）+ 开始新会话
            LevelLoad(new string[] { "level", "load", meta.Level });
            // 回放会话日志：恢复游玩期间的放置/移除（ReplayFrame 直接应用，不触发帧提交回调不写日志）
            foreach (string line in logLines)
            {
                string t = line.Trim();
                if (t.Length == 0 || t.StartsWith("#")) { continue; }
                try
                {
                    var frame = JsonConvert.DeserializeObject<List<ChangeRecord>>(t);
                    var replay = _kernel.ReplayFrame(frame);
                    if (!replay.Success) { System.Console.WriteLine("[会话] 日志回放失败: " + replay.Message); break; }
                    SyncPoolFromChanges(frame);
                }
                catch (Exception e) { System.Console.WriteLine("[会话] 日志解析失败: " + e.Message); break; }
            }
            // 回放后原样写回会话日志（BeginSession 已清空）：地图状态 = 关卡预置 + 日志变更，
            // 写回保证下次重启仍基于完整变更恢复（否则恢复后未再提交的地图变更会在下一次重启丢失）
            if (logLines.Length > 0)
            {
                try { File.WriteAllLines(_sessionLogPath, logLines); }
                catch (Exception e) { System.Console.WriteLine("[会话] 日志写回失败: " + e.Message); }
            }
            // 恢复顾客与营业额（会话快照优先；失败回退关卡初始组）
            if (sfile != null)
            {
                _customers = sfile.Customers ?? new List<Customer>();
                // 收益字典恢复：新版优先；旧版 Turnover 字段迁移为"营业额"键（与关卡方案 reward 中文键名一致，首次保存后改写为新格式）
                if (sfile.Earnings != null)
                {
                    _earnings = sfile.Earnings;
                }
                else
                {
                    _earnings = new Dictionary<string, double>();
                    if (sfile.Turnover > 0) { _earnings["营业额"] = sfile.Turnover; }
                }
                _customerMarkers = new Dictionary<string, Marker>();
                for (int i = 0; i < _customers.Count; i++)
                {
                    _customerMarkers[_customers[i].Id] = MarkerPool[i % MarkerPool.Length];
                }
            }
            // 回放后统一对齐角色元素（无论顾客来源：会话快照/关卡初始组，回放日志可能清掉/搬移 Character；
            // 保证每个顾客脚下恰好 1 个；对齐提交前临时摘回调，避免对齐变更写入会话日志）
            _sessionActive = false;
            AlignCustomerElements();
            _kernel.EnterNextFrame();
            _sessionActive = true;
            // 编辑模式恢复：解绑当前关卡显示（内容来源 _levelName 保留，reset 仍回本关卡）
            if (_mode == "edit") { _currentLevel = null; }
            // 恢复后写回顾客快照（BeginSession 已清空 customers.json）：下次重启恢复顾客位置与营业额
            SaveCustomers();
            System.Console.WriteLine("[会话] 已恢复: " + meta.Level + "（模式 " + _mode + "，顾客 " + _customers.Count + " 个，池 " + _elementPool.Count + " 类，收益 " + _earnings.Count + " 项）");
        }

        /// <summary>
        /// 按关卡文件预置指令段生成布局黑名单：PlaceGenerator 的产生器 id 入元组集；
        /// AddElement 的地格元素入字典（排除 Character 顾客专属元素，同格同名合并数量）。
        /// 黑名单无独立存储——它就是关卡文件状态的镜像，编辑模式修改并保存关卡即重新定义黑名单。
        /// </summary>
        private static void BuildBlacklist(LevelFile file)
        {
            _blacklistGenerators = new HashSet<string>();
            _blacklistElements = new Dictionary<string, Dictionary<string, int>>();
            if (file.PresetCommands == null) { return; }
            foreach (ChangeRecord r in file.PresetCommands)
            {
                if (r.Type == ChangeType.PlaceGenerator && !string.IsNullOrEmpty(r.Key))
                {
                    _blacklistGenerators.Add(r.Key);
                }
                else if (r.Type == ChangeType.AddElement && !string.IsNullOrEmpty(r.Key) && r.Value > 0)
                {
                    if (r.Key == "Character") { continue; }
                    string cellKey = r.X + "," + r.Y;
                    Dictionary<string, int> cell;
                    if (!_blacklistElements.TryGetValue(cellKey, out cell))
                    {
                        cell = new Dictionary<string, int>();
                        _blacklistElements[cellKey] = cell;
                    }
                    int cnt;
                    cell.TryGetValue(r.Key, out cnt);
                    cell[r.Key] = cnt + r.Value;
                }
            }
        }

        /// <summary>
        /// 加载关卡：重建内核（维度/地图/产生器注册）→ 回放预置指令段恢复预放置 → 载入顾客初始组。
        /// 营业额与帧计数清零（新关卡 = 新经营起点）；新内核未挂接编辑日志回调，加载后的帧提交不写 data/log.jsonl，
        /// 改由会话回调写 data/session/log.jsonl。
        /// </summary>
        private static bool LevelLoad(string[] parts)
        {
            if (parts.Length != 3)
            {
                System.Console.WriteLine("用法: level load <关卡名>");
                return true;
            }
            string name = parts[2];
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "levels", name + ".json");
            if (!File.Exists(path)) { System.Console.WriteLine("[关卡] 关卡不存在: " + name + "（level list 查看全部关卡）"); return true; }
            LevelFile file;
            try { file = JsonConvert.DeserializeObject<LevelFile>(ReadJsonText(path)); }
            catch (Exception e) { System.Console.WriteLine("[关卡] 关卡解析失败: " + e.Message); return true; }
            if (file == null) { System.Console.WriteLine("[关卡] 关卡文件为空"); return true; }
            // 旧版关卡文件方案缺 id：按序号补齐（S1/S2…），保证标签展示与再保存一致性
            AtmosphereKernelCore.EnsureSchemeIds(file.Generators);
            // 重建内核：维度/地图尺寸/产生器注册（Bootstrap 直接生效，不入待定队列、不写日志）
            int mw = file.MapWidth > 0 ? file.MapWidth : 30;   // 旧关卡文件无尺寸字段时回退默认 30×30
            int mh = file.MapHeight > 0 ? file.MapHeight : 30;
            AtmosphereKernelCore kernel;
            try { kernel = new AtmosphereKernelCore(mw, mh); }
            catch (ArgumentException e) { System.Console.WriteLine("[关卡] 地图尺寸非法: " + e.Message); return true; }
            var boot = kernel.Bootstrap(new KernelConfig
            {
                Dimensions = file.Dimensions,
                MapWidth = mw,
                MapHeight = mh,
                Generators = file.Generators,
                Kernels = file.Kernels
            });
            if (!boot.Success) { System.Console.WriteLine("[关卡] 加载失败: " + boot.Message); return true; }
            // 回放预置指令段：恢复预放置（产生器放置 + 元素放置；直接应用不写日志）
            if (file.PresetCommands != null && file.PresetCommands.Count > 0)
            {
                var replay = kernel.ReplayFrame(file.PresetCommands);
                if (!replay.Success) { System.Console.WriteLine("[关卡] 预置指令回放失败: " + replay.Message); return true; }
            }
            _kernel = kernel;
            // 布局黑名单：按关卡文件预置指令段生成（仅 play 模式生效；编辑模式修改并保存关卡 = 重新定义黑名单）
            BuildBlacklist(file);
            // 顾客初始组载入（仅初始配置；Target/交互等运行时字段清空，随帧重新决策）
            _customers = new List<Customer>();
            _customerMarkers = new Dictionary<string, Marker>();
            foreach (LevelCustomer lc in file.Customers)
            {
                var vec = new Dictionary<string, float>(lc.Vector);
                var c = new Customer
                {
                    Id = lc.Id, X = lc.InitX, Y = lc.InitY,
                    InitX = lc.InitX, InitY = lc.InitY,
                    Radius = lc.Radius, Speed = lc.Speed,
                    Vector = new Dictionary<string, float>(vec),
                    InitVector = new Dictionary<string, float>(vec)
                };
                _customers.Add(c);
                _customerMarkers[c.Id] = MarkerPool[(_customers.Count - 1) % MarkerPool.Length];
            }
            // 收益字典与帧计数随新关卡清零（加载即新经营起点）；当前关卡名记录供会话恢复
            _earnings.Clear();
            _frameCount = 0;
            _currentLevel = name;
            _levelName = name;   // 内容来源标记：模式切换不清，reset 据此恢复关卡预设
            // 顾客回收池随新关卡清空（mapsize 回收属编辑会话，加载关卡即新会话）
            _customerPool.Clear();
            // 元素池初始化：直接读取关卡配置 elements 全量作为可放置额度（板上预放置由指令段恢复，独立于池；
            // elem place 扣池、elem take 回池，耗尽不可再放）
            _elementPool = new Dictionary<string, int>(file.Elements);
            // 编辑库存随关卡同步：加载关卡后编辑模式"未放置元素" = 关卡 elements（关卡级资源池，与游玩池同源）；
            // 不主动落盘——自由编辑态（无关卡）的库存资产保留于 inventory.json，关卡内操作时自然覆盖
            _inventory = new Dictionary<string, int>(file.Elements);
            // 角色元素对齐（入队）→ 推帧提交对齐 + 生成氛围图（对齐帧在挂接会话回调前提交，不写会话日志）
            AlignCustomerElements();
            _kernel.EnterNextFrame();
            // 会话开始：data/session/ 清空重建（meta 关卡 ID+模式，帧提交追加会话日志，顾客落盘走 session/customers.json）
            BeginSession(name);
            var gens = _kernel.GetAllGenerators();
            int placed = 0;
            if (gens.Success)
            {
                foreach (GeneratorConfig g in gens.Data)
                {
                    if (_kernel.GetGeneratorPosition(g.Id).Success) { placed++; }
                }
            }
            System.Console.WriteLine("[关卡] 已加载 " + path + "：维度 " + file.Dimensions.Count + " 个，产生器 "
                + (gens.Success ? gens.Data.Count.ToString() : "?") + " 个（放置 " + placed + " 个），元素池 " + file.Elements.Count
                + " 类（剩余 " + _elementPool.Count + " 类可放置），顾客 " + _customers.Count + " 个（营业额从 0 开始）");
            return true;
        }

        /// <summary>
        /// 保存关卡：当前编辑状态 → data/levels/&lt;名&gt;.json。
        /// 元素池 = 当前库存量（未放置资源，加载后池 = 本字段全量）；指令段 = 当前地图全部放置（逐格 AddElement + 已放置产生器 PlaceGenerator）；顾客取初始配置组。
        /// </summary>
        private static bool LevelSave(string[] parts)
        {
            if (parts.Length != 3)
            {
                System.Console.WriteLine("用法: level save <关卡名>");
                return true;
            }
            string name = parts[2];
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                System.Console.WriteLine("[关卡] 非法关卡名: " + name + "（不能包含文件名非法字符）");
                return true;
            }
            var file = new LevelFile { Name = name };
            // 维度（键序即注册顺序）与地图尺寸
            var raw = _kernel.GetRawAtmosphereMap();
            if (!raw.Success) { System.Console.WriteLine("[关卡] 保存失败: " + raw.Message); return true; }
            file.Dimensions = new List<string>(raw.Data.Keys);
            file.MapWidth = _kernel.Width;
            file.MapHeight = _kernel.Height;
            // 产生器注册（含交互方案）
            var gens = _kernel.GetAllGenerators();
            if (!gens.Success) { System.Console.WriteLine("[关卡] 保存失败: " + gens.Message); return true; }
            file.Generators = gens.Data;
            // 卷积核：逐维度读取当前核（行优先扁平数组），加载时按维度恢复
            file.Kernels = new Dictionary<string, double[]>();
            foreach (string dim in file.Dimensions)
            {
                var k = _kernel.GetKernel(dim);
                if (!k.Success) { System.Console.WriteLine("[关卡] 保存失败: " + k.Message); return true; }
                file.Kernels[dim] = k.Data;
            }
            // 元素：指令段 = 逐格逐类型 AddElement（预放置全量）；元素池 = 库存量（未放置资源，
            // 加载后池 = 本字段全量；预放置由指令段恢复，不入池额度，避免重复计算）
            var elems = _kernel.GetCellElements();
            if (!elems.Success) { System.Console.WriteLine("[关卡] 保存失败: " + elems.Message); return true; }
            foreach (KeyValuePair<string, Dictionary<string, int>> cell in elems.Data)
            {
                string[] xy = cell.Key.Split(',');
                int x = int.Parse(xy[0]);
                int y = int.Parse(xy[1]);
                foreach (KeyValuePair<string, int> kv in cell.Value)
                {
                    file.PresetCommands.Add(new ChangeRecord { Type = ChangeType.AddElement, X = x, Y = y, Key = kv.Key, Value = kv.Value });
                }
            }
            file.Elements = new Dictionary<string, int>(_inventory);
            // 已放置产生器 → PlaceGenerator 指令（未放置的产生器仅注册，加载后保留在管理页待放置）
            int placedCount = 0;
            foreach (GeneratorConfig g in gens.Data)
            {
                var pos = _kernel.GetGeneratorPosition(g.Id);
                if (pos.Success)
                {
                    file.PresetCommands.Add(new ChangeRecord { Type = ChangeType.PlaceGenerator, X = pos.Data[0], Y = pos.Data[1], Key = g.Id });
                    placedCount++;
                }
            }
            // 顾客初始配置组（Init 缺失时回退当前位置）
            foreach (Customer c in _customers)
            {
                file.Customers.Add(new LevelCustomer
                {
                    Id = c.Id,
                    InitX = c.InitX ?? c.X,
                    InitY = c.InitY ?? c.Y,
                    Radius = c.Radius,
                    Speed = c.Speed,
                    Vector = new Dictionary<string, float>(c.InitVector != null ? c.InitVector : c.Vector)
                });
            }
            // 落盘 data/levels/<名>.json
            string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "levels");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, name + ".json");
            File.WriteAllText(path, JsonConvert.SerializeObject(file, Formatting.Indented));
            System.Console.WriteLine("[关卡] 已保存 " + path + "：维度 " + file.Dimensions.Count + " 个，产生器 " + file.Generators.Count
                + " 个（放置 " + placedCount + " 个），元素池 " + file.Elements.Count + " 类，顾客 " + file.Customers.Count + " 个");
            return true;
        }

        // ==================== 编辑库存（inventory） ====================

        /// <summary>
        /// 编辑模式库存命令：inventory add/remove/list。库存持久化 data/inventory.json（元素类型 → 数量），
        /// level save 时并入关卡元素池（池 = 地图总量 + 库存量）；reset 保留（编辑资产，同 config.json 不恢复）。
        /// </summary>
        private static bool InventoryCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: inventory <add|remove|list> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            if (sub == "add" && parts.Length == 4)
            {
                string element = parts[2];
                int count = ParseInt(parts[3], "inventory add <元素> <数量>");
                if (count == 0) { System.Console.WriteLine("[错误] 数量不能为 0"); return true; }
                if (count < 0)
                {
                    // 负数 = 减少剩余库存（不足拒绝），与 inventory remove 同语义但合并入口
                    int cur;
                    _inventory.TryGetValue(element, out cur);
                    if (cur < -count)
                    {
                        System.Console.WriteLine("[错误] 库存不足: " + element + "（现有 " + cur + "，无法减少 " + (-count) + "）");
                        return true;
                    }
                    int left = cur + count;
                    if (left <= 0) { _inventory.Remove(element); }
                    else { _inventory[element] = left; }
                    SaveInventory();
                    System.Console.WriteLine("[库存] " + element + " " + count + "（剩余 " + (left <= 0 ? 0 : left) + "）");
                    return true;
                }
                int ccur;
                _inventory.TryGetValue(element, out ccur);
                _inventory[element] = ccur + count;
                SaveInventory();
                System.Console.WriteLine("[库存] " + element + " +" + count + "（现有 " + _inventory[element] + "）");
                return true;
            }
            if (sub == "remove" && parts.Length == 4)
            {
                string element = parts[2];
                int count = ParseInt(parts[3], "inventory remove <元素> <数量>");
                if (count <= 0) { System.Console.WriteLine("[错误] 数量必须为正数"); return true; }
                int cur;
                if (!_inventory.TryGetValue(element, out cur) || cur < count)
                {
                    System.Console.WriteLine("[错误] 库存不足: " + element + "（现有 " + cur + "）");
                    return true;
                }
                int left = cur - count;
                if (left <= 0) { _inventory.Remove(element); }
                else { _inventory[element] = left; }
                SaveInventory();
                System.Console.WriteLine("[库存] " + element + " -" + count + "（剩余 " + (left <= 0 ? 0 : left) + "）");
                return true;
            }
            if (sub == "list")
            {
                if (_inventory.Count == 0) { System.Console.WriteLine("[库存] （空）"); return true; }
                System.Console.WriteLine("[库存] 共 " + _inventory.Count + " 类:");
                foreach (KeyValuePair<string, int> kv in _inventory) { System.Console.WriteLine("    " + kv.Key + " ×" + kv.Value); }
                return true;
            }
            System.Console.WriteLine("用法: inventory <add|remove|list> ...");
            return true;
        }

        /// <summary>库存落盘 data/inventory.json（覆盖写）。</summary>
        private static void SaveInventory()
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "data", "inventory.json");
            File.WriteAllText(path, JsonConvert.SerializeObject(_inventory, Formatting.Indented));
        }

        // ==================== 游玩元素池（elem） ====================

        /// <summary>
        /// 元素池命令：elem pool 查看剩余；elem place 扣池放置；elem take 移除回池。
        /// 池对象双语义：edit 模式 = 库存（_inventory，mapsize 回收进/level save 写入关卡）；play 模式 = 关卡元素池（_elementPool，
        /// 剩余 = 关卡 Elements 全量）。池耗尽拒绝放置；移除回池可再放。
        /// </summary>
        private static bool ElementCommand(string[] parts)
        {
            if (parts.Length < 2)
            {
                System.Console.WriteLine("用法: elem <place|take|pool> ...");
                return true;
            }
            string sub = parts[1].ToLowerInvariant();
            Dictionary<string, int> pool = ActivePool();
            if (sub == "pool")
            {
                if (pool.Count == 0) { System.Console.WriteLine("[池] （空）"); return true; }
                System.Console.WriteLine("[池] 剩余可放置 (" + (_mode == "play" ? "游玩池" : "库存") + "):");
                foreach (KeyValuePair<string, int> kv in pool) { System.Console.WriteLine("    " + kv.Key + " ×" + kv.Value); }
                return true;
            }
            if ((sub == "place" || sub == "take") && parts.Length == 6)
            {
                string usage = "elem " + sub + " <x> <y> <元素> <数量>";
                int x = ParseInt(parts[2], usage);
                int y = ParseInt(parts[3], usage);
                string element = parts[4];
                int count = ParseInt(parts[5], usage);
                if (count <= 0) { System.Console.WriteLine("[错误] 数量必须为正数"); return true; }
                if (sub == "place")
                {
                    if (element == "Character")
                    {
                        // 角色元素例外：不占元素池额度（顾客专属，随顾客创建/移动/回收自动管理），永远允许放置
                        System.Console.WriteLine(_kernel.AddElement(x, y, element, count));
                        return true;
                    }
                    // 扣池：池剩余不足则拒绝放置
                    int cur;
                    if (!pool.TryGetValue(element, out cur) || cur < count)
                    {
                        System.Console.WriteLine("[错误] 元素池不足: " + element + "（剩余 " + (cur > 0 ? cur : 0) + "）");
                        return true;
                    }
                    var r = _kernel.AddElement(x, y, element, count);
                    System.Console.WriteLine(r);
                    if (!r.Success) { return true; }
                    int left = cur - count;
                    if (left <= 0) { pool.Remove(element); }
                    else { pool[element] = left; }
                    if (_mode == "edit") { SaveInventory(); }   // 编辑模式池 = 库存，落盘保持资产持久
                    System.Console.WriteLine("[池] " + element + " -" + count + "（剩余 " + (left <= 0 ? 0 : left) + "）");
                    return true;
                }
                // take：从地图移除回池（先校验该格现有量，不足拒绝）
                var cnt = _kernel.GetElementCount(x, y, element);
                if (!cnt.Success) { System.Console.WriteLine(cnt); return true; }
                if (cnt.Data < count)
                {
                    System.Console.WriteLine("[错误] 该格 " + element + " 现有 " + cnt.Data + "，不足移除 " + count);
                    return true;
                }
                // 黑名单部分保护（仅 play 模式）：预置元素至少保留黑名单数量，take 后跌破拒绝（增量部分可回收）
                if (_mode == "play")
                {
                    Dictionary<string, int> blCell;
                    int bl;
                    if (_blacklistElements.TryGetValue(x + "," + y, out blCell)
                        && blCell.TryGetValue(element, out bl) && bl > 0 && cnt.Data - count < bl)
                    {
                        System.Console.WriteLine("[拒绝] play 模式: (" + x + "," + y + ") " + element + " 属关卡预置（黑名单 " + bl + "），最多可回收 " + (cnt.Data - bl) + " 个");
                        return true;
                    }
                }
                var r2 = _kernel.RemoveElement(x, y, element, count);
                System.Console.WriteLine(r2);
                if (!r2.Success) { return true; }
                if (element == "Character")
                {
                    // 角色元素例外：移除不入池（顾客专属，不占池额度，不参与库存持久化）
                    return true;
                }
                int have;
                pool.TryGetValue(element, out have);
                pool[element] = have + count;
                if (_mode == "edit") { SaveInventory(); }
                System.Console.WriteLine("[池] " + element + " +" + count + "（剩余 " + pool[element] + "）");
                return true;
            }
            System.Console.WriteLine("用法: elem <place|take|pool> ...");
            return true;
        }

        // ==================== 帮助 ====================

        private static void PrintHelp()
        {
            System.Console.WriteLine("==== 命令列表 ====");
            System.Console.WriteLine("  地格元素 (API-1):");
            System.Console.WriteLine("    add <x> <y> <元素> <数量>        增加元素");
            System.Console.WriteLine("    remove <x> <y> <元素> <数量>     减少元素");
            System.Console.WriteLine("    set <x> <y> <元素> <数量>        设置元素数量(0=移除键)");
            System.Console.WriteLine("    get <x> <y> <元素>               查询单格单元素数量");
            System.Console.WriteLine("  产生器 (API-2):");
            System.Console.WriteLine("    gen add <id> <range> <规则>      注册产生器, 规则=元素:维度:权重[,元素:维度:权重...] 如 Dancer:情色:4");
            System.Console.WriteLine("    gen place <id> <x> <y>           放置产生器");
            System.Console.WriteLine("    gen list                         列出全部产生器");
            System.Console.WriteLine("    gen get <id>                     查询指定产生器");
            System.Console.WriteLine("    gen remove <id>                  移除产生器");
            System.Console.WriteLine("    gen unplace <id>                 取消产生器放置(保留注册, gen place 可重新放置)");
            System.Console.WriteLine("    gen range <id> <range>           修改产生器范围");
            System.Console.WriteLine("    gen scheme <id> <触发> <影响> [时长]  追加交互方案, 触发=维度:>3,拥挤:<-音乐, 影响=酒意:+2, 时长默认1帧");
            System.Console.WriteLine("  维度 (API-4):");
            System.Console.WriteLine("    dim add <name> [核]              注册维度, 核为逗号分隔扁平数组(可选, 默认3×3全1)");
            System.Console.WriteLine("    dim kernel <name> [核]         修改维度卷积核(逗号分隔扁平数组, 省略=重置默认3×3全1)");
            System.Console.WriteLine("  顾客倾向 (API-3):");
            System.Console.WriteLine("    target <x> <y> <radius> <向量>   计算移动目标并打印倾向图, 向量=维度:值[,维度:值...] 如 情色:10,拥挤:-5");
            System.Console.WriteLine("    tendency <向量>                  打印全图倾向矩阵");
            System.Console.WriteLine("  氛围图 (API-5):");
            System.Console.WriteLine("    maps                            打印全部维度原始+卷积氛围矩阵");
            System.Console.WriteLine("  帧 (API-6/7):");
            System.Console.WriteLine("    frame                           推进一帧(提交待定变更, 写日志, 打印矩阵, 移动全部顾客)");
            System.Console.WriteLine("    pending                         查看本帧待定变更");
            System.Console.WriteLine("  顾客 (控制台层, 独立持久化 customers.json):");
            System.Console.WriteLine("    cust add <x> <y> [radius] <向量> [stall <n>] 添加顾客(半径可选默认5, 停滞帧数可选默认1, 自动编号), 向量=维度:值[,维度:值...]");
            System.Console.WriteLine("    cust list                       列出全部顾客及当前位置");
            System.Console.WriteLine("    cust remove <id>                移除顾客");
            System.Console.WriteLine("    cust move <id> <x> <y>          瞬移顾客并更新默认位置(Character 元素同步迁移)");
            System.Console.WriteLine("    cust recycle <id>                回收顾客到回收池(清运行时状态, cust place 放回地图)");
            System.Console.WriteLine("    cust pool                       查看回收池顾客(mapsize 清板/回收时移入)");
            System.Console.WriteLine("    cust place <id> [x] [y]         从回收池放回地图(坐标省略回初始位置)");
            System.Console.WriteLine("    quiet                           切换帧输出精简模式(关闭氛围图/倾向图, 仅保留移动输出)");
            System.Console.WriteLine("    play                            自动播放 1 帧/秒, 按 q 退出回单帧模式");
            System.Console.WriteLine("    hist [帧号]                     查看播放历史帧快照(退出播放后回溯)");
            System.Console.WriteLine("    preset mark                      将当前全部日志标注为预设段(#PRESET_END#), reset 保留并自动重放");
            System.Console.WriteLine("    level save <关卡名>              将当前编辑状态保存为关卡文件(data/levels/, 含规则/方案/元素池/顾客初始组/预放置)");
            System.Console.WriteLine("    level list                        列出本地全部关卡");
            System.Console.WriteLine("    level load <关卡名>              加载关卡(重建内核+回放预置指令+载入顾客初始组, 营业额从0开始, 加载后作为当前地图可继续编辑/游玩)");
            System.Console.WriteLine("    mode                            查询当前模式(edit/play)");
            System.Console.WriteLine("    mode play|edit                  切换游玩/编辑模式(游玩模式仅关卡加载与元素/产生器放置, 配置修改被拦截)");
            System.Console.WriteLine("    mapsize <宽> <高>               调整地图大小(元素回收进库存、顾客移入回收池, 产生器位置清空, 日志清空; 游玩模式禁用)");
            System.Console.WriteLine("  编辑库存 (持久化 data/inventory.json):");
            System.Console.WriteLine("    inventory add <元素> <数量>       库存增加(level save 并入关卡元素池, 池=地图总量+库存量; 负数=减少剩余库存, 不足拒绝)");
            System.Console.WriteLine("    inventory remove <元素> <数量>    库存减少(不足拒绝, 清零自动移除条目)");
            System.Console.WriteLine("    inventory list                    列出全部库存");
            System.Console.WriteLine("  元素池 (双语义: 编辑模式=库存, 游玩模式=关卡元素池):");
            System.Console.WriteLine("    elem pool                         查看当前池剩余可放置(编辑=库存/游玩=元素池)");
            System.Console.WriteLine("    elem place <x> <y> <元素> <数量>  从当前池扣取放置元素(池耗尽拒绝)");
            System.Console.WriteLine("    elem take <x> <y> <元素> <数量>   从地图移除元素回当前池(可再放, 编辑模式自动存库存)");
            System.Console.WriteLine("  其他:");
            System.Console.WriteLine("    demo                            一键演示老色批场景(幂等)");
            System.Console.WriteLine("    randtest                        一键随机测试: 随机产生器+地格元素+随机顾客(不新增维度)");
            System.Console.WriteLine("    eval <表达式> <向量>             求值交互表达式(数值/维度名/四则运算/括号), 如 eval 酒意*2+音乐 酒意:3,音乐:4");
            System.Console.WriteLine("    reset                           清空变更日志并恢复初始配置(config.json不变)；关卡会话下则重新加载当前关卡恢复关卡预设");
            System.Console.WriteLine("    help                            显示本帮助");
            System.Console.WriteLine("    quit / exit / q                 退出");
        }

        // ==================== 参数解析 ====================

        private static int ParseInt(string s, string usage)
        {
            try { return int.Parse(s); }
            catch { throw new ArgumentException("参数无效，用法: " + usage); }
        }

        /// <summary>解析顾客向量：维度:值[,维度:值...]，缺失维度由内核补 0。</summary>
        private static Dictionary<string, float> ParseVector(string text)
        {
            var dict = new Dictionary<string, float>();
            foreach (string token in text.Split(','))
            {
                string[] t = token.Split(':');
                if (t.Length != 2) { throw new ArgumentException("向量格式应为 维度:值[,维度:值...]，如 情色:10,拥挤:-5"); }
                dict[t[0]] = float.Parse(t[1]);
            }
            return dict;
        }

        // ==================== 交互表达式求值（调试） ====================

        /// <summary>eval &lt;表达式&gt; &lt;维度:值[,维度:值...]&gt;：表达式支持数值/维度名/四则运算/括号，表达式可加引号。</summary>
        private static bool Eval(string[] parts)
        {
            if (parts.Length < 3)
            {
                System.Console.WriteLine("用法: eval <表达式> <维度:值[,维度:值...]>");
                return true;
            }
            string expr = parts[1].Trim('"');
            Dictionary<string, float> vector = ParseVector(parts[parts.Length - 1]);
            var result = _kernel.EvaluateExpression(expr, vector);
            if (result.Success)
            {
                System.Console.WriteLine("[OK] " + expr + " = " + result.Data.ToString("0.####"));
            }
            else
            {
                System.Console.WriteLine(result);
            }
            return true;
        }

        /// <summary>解析卷积核：逗号分隔扁平数组（行优先，长度必须为奇数平方，内核校验）。</summary>
        private static double[] ParseKernel(string text)
        {
            string[] tokens = text.Split(',');
            var arr = new double[tokens.Length];
            for (int i = 0; i < tokens.Length; i++) { arr[i] = double.Parse(tokens[i]); }
            return arr;
        }

        // ==================== 矩阵打印（热力图着色） ====================

        /// <summary>按地图视觉方向打印矩阵（Ironbow 热力图着色，参照 Tools\HeatmapTool），行 = y（自上而下），列 = x（自左向右）。</summary>
        private static void PrintMap(string title, float[,] map)
        {
            // 网页模式：地图绘制由前端 3D 渲染替代，日志区只保留操作反馈
            if (_webMode) { return; }
            System.Console.WriteLine("  " + title + "（行 y↓，列 x→）：");
            float min = float.MaxValue;
            float max = float.MinValue;
            for (int y = 0; y < map.GetLength(1); y++)
            {
                for (int x = 0; x < map.GetLength(0); x++)
                {
                    if (map[x, y] < min) { min = map[x, y]; }
                    if (map[x, y] > max) { max = map[x, y]; }
                }
            }
            for (int y = 0; y < map.GetLength(1); y++)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("    ");
                for (int x = 0; x < map.GetLength(0); x++)
                {
                    float v = map[x, y];
                    ConsoleColor bg = HeatColor.Background(v, min, max);
                    sb.Append(AnsiColor.Bg(bg) + AnsiColor.Fg(HeatColor.Foreground(bg)) + FormatCell(v).PadLeft(4) + " ");
                }
                sb.Append(AnsiColor.Reset);
                System.Console.WriteLine(sb.ToString());
            }
        }

        /// <summary>
        /// 矩阵单元格格式化：宽度不超过 4（含负号/小数点），超出则逐级舍入（保留 2 位 → 1 位 → 整数）。
        /// </summary>
        private static string FormatCell(float v)
        {
            string s = v.ToString("0.##");
            if (s.Length <= 4) { return s; }
            s = v.ToString("0.#");
            if (s.Length <= 4) { return s; }
            return v.ToString("0");
        }
    }

    /// <summary>
    /// 热力图着色（参照 Tools\HeatmapTool\HeatmapTool.cs）：
    /// Ironbow 渐变（黑→深蓝→蓝→青→黄绿→橙→红→白）分段线性插值，
    /// 控制台 16 色下映射到最近的 ConsoleColor；字符前景按背景亮度自动黑/白（阈值 0.55）。
    /// </summary>
    internal static class HeatColor
    {
        private static readonly double[] IronPos = new double[] { 0.0, 0.125, 0.375, 0.5, 0.625, 0.75, 0.875, 1.0 };

        private static readonly int[][] IronRgb = new int[][]
        {
            new int[] { 0, 0, 0 },        // 黑
            new int[] { 0, 0, 143 },      // 深蓝
            new int[] { 0, 60, 200 },     // 蓝
            new int[] { 0, 200, 200 },    // 青
            new int[] { 143, 200, 0 },    // 黄绿
            new int[] { 200, 60, 0 },     // 橙
            new int[] { 200, 0, 0 },      // 红
            new int[] { 255, 255, 255 }   // 白
        };

        /// <summary>Windows 控制台 16 色，索引与 ConsoleColor 枚举值一一对应。</summary>
        private static readonly int[][] PaletteRgb = new int[][]
        {
            new int[] { 0, 0, 0 },          // Black
            new int[] { 0, 0, 128 },        // DarkBlue
            new int[] { 0, 128, 0 },        // DarkGreen
            new int[] { 0, 128, 128 },      // DarkCyan
            new int[] { 128, 0, 0 },        // DarkRed
            new int[] { 128, 0, 128 },      // DarkMagenta
            new int[] { 128, 128, 0 },      // DarkYellow
            new int[] { 192, 192, 192 },    // Gray
            new int[] { 128, 128, 128 },    // DarkGray
            new int[] { 0, 0, 255 },        // Blue
            new int[] { 0, 255, 0 },        // Green
            new int[] { 0, 255, 255 },      // Cyan
            new int[] { 255, 0, 0 },        // Red
            new int[] { 255, 0, 255 },      // Magenta
            new int[] { 255, 255, 0 },      // Yellow
            new int[] { 255, 255, 255 }     // White
        };

        public static ConsoleColor Background(double v, double min, double max)
        {
            double t = (max == min) ? 0.5 : (v - min) / (max - min);
            return NearestPalette(Ironbow(t));
        }

        /// <summary>字符前景：按背景亮度自动黑/白（与 HeatmapTool.TextColor 同一阈值 0.55）。</summary>
        public static ConsoleColor Foreground(ConsoleColor bg)
        {
            int[] rgb = PaletteRgb[(int)bg];
            double lum = (0.299 * rgb[0] + 0.587 * rgb[1] + 0.114 * rgb[2]) / 255.0;
            return lum > 0.55 ? ConsoleColor.Black : ConsoleColor.White;
        }

        /// <summary>Ironbow 渐变插值（与 HeatmapTool 完全一致）。</summary>
        private static int[] Ironbow(double t)
        {
            if (t <= 0) { return IronRgb[0]; }
            if (t >= 1) { return IronRgb[IronRgb.Length - 1]; }
            for (int k = 1; k < IronPos.Length; k++)
            {
                if (t <= IronPos[k])
                {
                    double f = (t - IronPos[k - 1]) / (IronPos[k] - IronPos[k - 1]);
                    int[] a = IronRgb[k - 1];
                    int[] b = IronRgb[k];
                    return new int[]
                    {
                        (int)Math.Round(a[0] + (b[0] - a[0]) * f),
                        (int)Math.Round(a[1] + (b[1] - a[1]) * f),
                        (int)Math.Round(a[2] + (b[2] - a[2]) * f)
                    };
                }
            }
            return IronRgb[IronRgb.Length - 1];
        }

        /// <summary>将 Ironbow RGB 映射到控制台 16 色中欧氏距离最近的一个。</summary>
        private static ConsoleColor NearestPalette(int[] rgb)
        {
            int best = 0;
            double bestDist = double.MaxValue;
            for (int i = 0; i < PaletteRgb.Length; i++)
            {
                double dr = rgb[0] - PaletteRgb[i][0];
                double dg = rgb[1] - PaletteRgb[i][1];
                double db = rgb[2] - PaletteRgb[i][2];
                double dist = dr * dr + dg * dg + db * db;
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = i;
                }
            }
            return (ConsoleColor)best;
        }
    }

    /// <summary>
    /// ANSI SGR 转义颜色（输出流无关）：颜色码作为字符串内容随输出流传递，
    /// 真实控制台、播放缓冲（StringWriter）重绘、重定向文件三种路径行为一致，
    /// 避免 Console.ForegroundColor 在非控制台流（play 模式帧缓冲）下静默失效。
    /// </summary>
    internal static class AnsiColor
    {
        /// <summary>ConsoleColor 枚举值（0-15）→ ANSI 前景色码；亮色（8-15）映射到 90-97。</summary>
        private static readonly int[] FgCodes =
        {
            30, 34, 32, 36, 31, 35, 33, 37,   // Black DarkBlue DarkGreen DarkCyan DarkRed DarkMagenta DarkYellow Gray
            90, 94, 92, 96, 91, 95, 93, 97    // DarkGray Blue Green Cyan Red Magenta Yellow White
        };

        /// <summary>前景色转义（如 \x1b[34m）。</summary>
        public static string Fg(ConsoleColor c) { return "\x1b[" + FgCodes[(int)c] + "m"; }

        /// <summary>背景色转义（前景码 +10：40-47 / 100-107）。</summary>
        public static string Bg(ConsoleColor c) { return "\x1b[" + (FgCodes[(int)c] + 10) + "m"; }

        /// <summary>重置全部属性。</summary>
        public const string Reset = "\x1b[0m";
    }
}
