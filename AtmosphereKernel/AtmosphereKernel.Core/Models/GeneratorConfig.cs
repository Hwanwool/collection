using Newtonsoft.Json;
using System.Collections.Generic;

namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 产生器规则：产生器受影响范围内，某类实体元素（Element）对某维度（Dimension）的权重贡献。
    /// </summary>
    public class GeneratorRule
    {
        /// <summary>实体元素类型，如 Dancer / Customer。</summary>
        [JsonProperty("element")]
        public string Element { get; set; }

        /// <summary>目标维度（标签）名称，如 情色 / 拥挤。</summary>
        [JsonProperty("dimension")]
        public string Dimension { get; set; }

        /// <summary>权重：范围内每 1 个该元素产生的氛围点数值。</summary>
        [JsonProperty("weight")]
        public double Weight { get; set; }

        public override string ToString()
        {
            return Element + " -> " + Dimension + " x" + Weight;
        }
    }

    /// <summary>
    /// 交互方案（配置层定义，交互执行留待后续实现）：
    /// 触发规则 Trigger 中每一被列出的维度需顾客均满足条件才可交互，未列出维度不检查；
    /// 交互影响 Effect 为交互后对顾客向量的改变，未标识维度不修改；
    /// 交互收益 Reward 为交互完成后一次性结算的收益（收益名 → 数值，全部键计入关卡收益字典），未标识不产生。
    /// </summary>
    public class InteractionScheme
    {
        /// <summary>方案标识（产生器内唯一；未指定时按序号自动生成 S1/S2…，旧数据加载时补齐）。</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>
        /// 触发规则：维度 → "&lt;操作符&gt;&lt;表达式&gt;"（操作符 &gt; &gt;= &lt; &lt;= = !=；
        /// 表达式为数值 / 维度名（取该顾客对应维度值）/ 四则运算式，求值时以顾客当前向量代入）。
        /// </summary>
        [JsonProperty("trigger")]
        public Dictionary<string, string> Trigger { get; set; } = new Dictionary<string, string>();

        /// <summary>
        /// 交互影响：维度 → 表达式（值首字符 + / - 为加减增量，无前缀为覆盖设置）。
        /// </summary>
        [JsonProperty("effect")]
        public Dictionary<string, string> Effect { get; set; } = new Dictionary<string, string>();

        /// <summary>交互耗时：完成此交互所需的逻辑帧数（判定与执行流程后续实现）。</summary>
        [JsonProperty("duration")]
        public int Duration { get; set; }

        /// <summary>
        /// 交互收益：收益名 → 数值（交互完成后一次性结算，全部键计入关卡收益字典；不参与氛围计算）。
        /// 配置约定：一般交互时间越长收益越高，由配值把握；不产生收益的交互（如休息区）不配置或填 0。
        /// </summary>
        [JsonProperty("reward")]
        public Dictionary<string, double> Reward { get; set; } = new Dictionary<string, double>();

        public override string ToString()
        {
            var t = new List<string>();
            foreach (var kv in Trigger) { t.Add(kv.Key + kv.Value); }
            var e = new List<string>();
            foreach (var kv in Effect) { e.Add(kv.Key + ":" + kv.Value); }
            var r = new List<string>();
            foreach (var kv in Reward) { r.Add(kv.Key + ":" + kv.Value); }
            string rewardText = r.Count == 0 ? "" : " 收益{" + string.Join(", ", r) + "}";
            string idText = string.IsNullOrEmpty(Id) ? "" : "[" + Id + "] ";
            return idText + "触发{ " + string.Join(", ", t) + " } → 影响{ " + string.Join(", ", e) + " }（" + Duration + "帧）" + rewardText;
        }
    }

    /// <summary>
    /// 氛围产生器配置（格式化数据，JSON 传入注册）。
    /// </summary>
    public class GeneratorConfig
    {
        /// <summary>产生器 ID（注册名，查找/放置/移除按此标识）。</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>默认受影响范围：方形半径（range=1 表示 3×3，Chebyshev 距离）。</summary>
        [JsonProperty("range")]
        public int Range { get; set; } = 1;

        /// <summary>规则列表：范围内元素计数 × 权重 累加为氛围点。</summary>
        [JsonProperty("rules")]
        public List<GeneratorRule> Rules { get; set; } = new List<GeneratorRule>();

        /// <summary>交互方案列表：触发规则 + 交互影响（配置层定义，不参与氛围计算）。</summary>
        [JsonProperty("interactions")]
        public List<InteractionScheme> Interactions { get; set; } = new List<InteractionScheme>();

        public override string ToString()
        {
            return "Generator[" + Id + "] range=" + Range + " {" + string.Join("; ", Rules) + "}";
        }
    }
}
