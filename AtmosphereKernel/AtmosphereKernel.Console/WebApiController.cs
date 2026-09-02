using EmbedIO;
using EmbedIO.Routing;
using EmbedIO.WebApi;
using System.Collections.Generic;

namespace AtmosphereKernel.Console
{
    // ==================== 快照模型 ====================
    // 前端 3D 渲染的全部数据契约：维度矩阵（原始 + 卷积）+ 顾客 + 产生器 + 本帧移动 + 反馈日志。
    // 注意：Swan 序列化器只反射 public 属性（字段一律忽略，序列化结果为 { }），因此全部使用属性。

    /// <summary>完整状态快照（GET /api/state 与 POST /api/frame 的响应体）。</summary>
    public class SnapshotResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; }
        public int Frame { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        /// <summary>维度名列表（与 Raw/Conv 的键一一对应，顺序即渲染 z 堆叠顺序）。</summary>
        public string[] Dimensions { get; set; }
        /// <summary>维度 → 原始氛围矩阵（行 = y，列 = x，浮点值）。</summary>
        public Dictionary<string, float[][]> Raw { get; set; }
        /// <summary>维度 → 卷积氛围矩阵（行 = y，列 = x，浮点值）。</summary>
        public Dictionary<string, float[][]> Conv { get; set; }
        /// <summary>地格元素快照（key = "x,y"，value = 元素名 → 数量；元素层文字渲染）。</summary>
        public Dictionary<string, Dictionary<string, int>> Elements { get; set; }
        public List<CustomerDto> Customers { get; set; }
        public List<GeneratorDto> Generators { get; set; }
        /// <summary>本帧实际发生位移的顾客（起始格 → 目标格），供前端轨迹线与平滑动画。</summary>
        public List<MoveDto> Moves { get; set; }
        /// <summary>本帧反馈日志行（操作反馈，无地图绘制）。</summary>
        public List<string> LogLines { get; set; }
        /// <summary>关卡收益字典（收益名 → 累计值，交互完成按方案 reward 全部键结算累加，徽章分键展示）。</summary>
        public Dictionary<string, double> Earnings { get; set; }
        /// <summary>旧版累计营业额（兼容字段 = Earnings 中 turnover 键，供旧前端过渡读取）。</summary>
        public double Turnover { get; set; }
        /// <summary>布局黑名单产生器 id 元组集（关卡加载时按关卡文件预置指令段生成，仅 play 模式生效）。</summary>
        public string[] BlacklistGenerators { get; set; }
        /// <summary>布局黑名单地格元素（"x,y" → 元素名 → 数量，排除 Character；仅 play 模式生效）。</summary>
        public Dictionary<string, Dictionary<string, int>> BlacklistElements { get; set; }
        /// <summary>本地关卡列表（data/levels/*.json 文件名去扩展名，排序），前端关卡面板渲染。</summary>
        public string[] Levels { get; set; }
        /// <summary>当前已加载的关卡名（level load 后设置；未加载/编辑模式为 null）。</summary>
        public string CurrentLevel { get; set; }
        /// <summary>当前运行模式：edit / play（服务端权限拦截依据，前端按钮态驱动）。</summary>
        public string Mode { get; set; }
        /// <summary>各维度当前卷积核（维度名 → 行优先扁平数组），前端卷积核管理面板显示/修改依据。</summary>
        public Dictionary<string, double[]> Kernels { get; set; }
        /// <summary>游玩模式元素池剩余（元素类型 → 可放置数量；level load 时 = 关卡 Elements 总量 − 板上预放置量，elem place 扣池 / elem take 回池）。</summary>
        public Dictionary<string, int> Pool { get; set; }
        /// <summary>编辑模式库存（元素类型 → 数量；持久化 data/inventory.json，level save 并入关卡元素池）。</summary>
        public Dictionary<string, int> Inventory { get; set; }
        /// <summary>顾客回收池（mapsize 清板时移入、cust place 放回地图；纯内存态，重启后丢失）。</summary>
        public List<CustomerDto> CustomerPool { get; set; }
    }

    /// <summary>顾客实体（快照）。MarkerChar/MarkerColor 为移动图标识符（形状 + 色板索引）。</summary>
    public class CustomerDto
    {
        public string Id { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int Radius { get; set; }
        public int Speed { get; set; }
        public Dictionary<string, float> Vector { get; set; }
        public Dictionary<string, float> InitVector { get; set; }
        public int? TargetX { get; set; }
        public int? TargetY { get; set; }
        public int? StallFrames { get; set; }
        public string InteractionId { get; set; }
        public int? InteractionSchemeIndex { get; set; }
        /// <summary>当前交互方案 id（产生器方案标识，标签展示用），无交互时 null。</summary>
        public string InteractionSchemeId { get; set; }
        public int? InteractionRemaining { get; set; }
        /// <summary>当前交互方案总帧数（前端倒计时分母），无交互时 null。</summary>
        public int? InteractionTotal { get; set; }
        /// <summary>标识符字符 code point（⬤/○/◆/◇/▲/△ → 前端柱体形状）。</summary>
        public int MarkerChar { get; set; }
        /// <summary>标识符色板索引（ConsoleColor 枚举值 1-15，前端映射 CSS 色）。</summary>
        public int MarkerColor { get; set; }
    }

    /// <summary>氛围产生器（快照）。未放置时 X/Y = -1。</summary>
    public class GeneratorDto
    {
        public string Id { get; set; }
        public int Range { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int InteractionCount { get; set; }
        public bool Placed { get; set; }
        /// <summary>触发规则列表（元素 → 维度 × 权重），管理列表展示。</summary>
        public List<GeneratorRuleDto> Rules { get; set; }
        /// <summary>交互方案摘要列表（触发/影响/时长），详情卡展示。</summary>
        public List<GeneratorSchemeDto> Schemes { get; set; }
    }

    /// <summary>产生器触发规则摘要。</summary>
    public class GeneratorRuleDto
    {
        public string Element { get; set; }
        public string Dimension { get; set; }
        public int Weight { get; set; }
    }

    /// <summary>产生器交互方案摘要。</summary>
    public class GeneratorSchemeDto
    {
        /// <summary>方案标识（产生器内唯一，未命名时自动 S1/S2…）。</summary>
        public string Id { get; set; }
        public int Duration { get; set; }
        public Dictionary<string, string> Trigger { get; set; }
        public Dictionary<string, string> Effect { get; set; }
        /// <summary>交互收益（收益名 → 数值，全部键计入关卡收益字典），未配置为空字典。</summary>
        public Dictionary<string, double> Reward { get; set; }
    }

    /// <summary>本帧顾客移动记录（起始格 → 目标格）。</summary>
    public class MoveDto
    {
        public string Id { get; set; }
        public int FromX { get; set; }
        public int FromY { get; set; }
        public int ToX { get; set; }
        public int ToY { get; set; }
    }

    // ==================== REST API ====================

    /// <summary>
    /// 网页模式 API：命令套壳（纯按钮驱动前端，无命令输入）。
    /// 响应为快照对象，由 EmbedIO 默认序列化器（Swan JSON）序列化。
    /// </summary>
    public class AtmosphereApiController : WebApiController
    {
        /// <summary>当前状态快照（不推帧）：维度矩阵 + 顾客 + 产生器。</summary>
        [Route(HttpVerbs.Get, "/state")]
        public SnapshotResponse State()
        {
            return Program.BuildStateSnapshot();
        }

        /// <summary>推进一帧并返回快照：含本帧反馈日志与移动记录。</summary>
        [Route(HttpVerbs.Post, "/frame")]
        public SnapshotResponse Frame()
        {
            return Program.ExecuteFrameForWeb();
        }

        /// <summary>执行控制命令（reset / preset mark / 其他 REPL 命令）：返回执行后完整快照（含命令反馈日志行）。</summary>
        [Route(HttpVerbs.Post, "/command")]
        public SnapshotResponse Command([QueryField] string c)
        {
            return Program.ExecuteCommandForWeb(c ?? "");
        }
    }
}
