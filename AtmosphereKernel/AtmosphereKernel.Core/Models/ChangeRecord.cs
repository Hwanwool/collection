using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Text;

namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 变更指令类型（JSON 序列化为字符串，保证变更日志可读）。
    /// 事务式模型：帧内修改进入待定队列，帧推进（EnterNextFrame）时统一提交并追加写入变更日志。
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ChangeType
    {
        /// <summary>地格元素数量增加：AddElement(格, 类型, 数量)。</summary>
        AddElement,

        /// <summary>地格元素数量减少：RemoveElement(格, 类型, 数量)。</summary>
        RemoveElement,

        /// <summary>地格元素数量设置：SetElement(格, 类型, 数量)（数量为 0 时移除键）。</summary>
        SetElement,

        /// <summary>注册新产生器：RegisterGenerator(配置 JSON)。</summary>
        RegisterGenerator,

        /// <summary>放置产生器到指定地格：PlaceGenerator(格, id, range?)。</summary>
        PlaceGenerator,

        /// <summary>移除指定地格上的产生器：RemoveGenerator(格, id)。</summary>
        RemoveGenerator,

        /// <summary>取消产生器放置（保留注册，仅清除位置）：UnplaceGenerator(id)，与 RemoveGenerator 的区别是不注销产生器。</summary>
        UnplaceGenerator,

        /// <summary>修改已放置产生器的受影响范围：SetGeneratorRange(格, id, 新range)。</summary>
        SetGeneratorRange,

        /// <summary>新增氛围维度：AddDimension(名称, 卷积核?)，默认 3×3 全 1 核。</summary>
        AddDimension,

        /// <summary>修改已存在维度的卷积核：SetKernel(名称, 卷积核)。</summary>
        SetKernel,

        /// <summary>为已注册产生器追加交互方案：AddInteractionScheme(产生器 id, 方案)。</summary>
        AddInteractionScheme
    }

    /// <summary>
    /// 单条变更指令记录：结构化字段 + ToString 格式化输出（API-7 返回元素）。
    /// </summary>
    public class ChangeRecord
    {
        /// <summary>变更类型。</summary>
        [JsonProperty("type")]
        public ChangeType Type { get; set; }

        /// <summary>地格横坐标（元素/产生器相关变更使用）。</summary>
        [JsonProperty("x")]
        public int X { get; set; }

        /// <summary>地格纵坐标。</summary>
        [JsonProperty("y")]
        public int Y { get; set; }

        /// <summary>主键：元素类型 / 产生器 id / 维度名称。</summary>
        [JsonProperty("key")]
        public string Key { get; set; }

        /// <summary>数量（元素变更）或新 range（SetGeneratorRange / PlaceGenerator）。</summary>
        [JsonProperty("value")]
        public int Value { get; set; }

        /// <summary>卷积核（AddDimension / SetKernel）：行优先扁平数组，null 表示默认 3×3 全 1。</summary>
        [JsonProperty("kernel")]
        public double[] Kernel { get; set; }

        /// <summary>产生器配置（RegisterGenerator）。</summary>
        [JsonProperty("config")]
        public GeneratorConfig Config { get; set; }

        /// <summary>交互方案（AddInteractionScheme）。</summary>
        [JsonProperty("scheme")]
        public InteractionScheme Scheme { get; set; }

        public override string ToString()
        {
            switch (Type)
            {
                case ChangeType.AddElement:
                case ChangeType.RemoveElement:
                case ChangeType.SetElement:
                    return Type + " (" + X + "," + Y + ") " + Key + " x" + Value;
                case ChangeType.RegisterGenerator:
                    return "RegisterGenerator " + (Config == null ? "null" : Config.ToString());
                case ChangeType.PlaceGenerator:
                    return "PlaceGenerator (" + X + "," + Y + ") " + Key;
                case ChangeType.RemoveGenerator:
                    return "RemoveGenerator " + Key;
                case ChangeType.UnplaceGenerator:
                    return "UnplaceGenerator " + Key;
                case ChangeType.SetGeneratorRange:
                    return "SetGeneratorRange " + Key + " -> range=" + Value;
                case ChangeType.AddDimension:
                    return "AddDimension " + Key + (Kernel == null ? " (默认核)" : " 核=" + KernelToString());
                case ChangeType.SetKernel:
                    return "SetKernel " + Key + " 核=" + KernelToString();
                case ChangeType.AddInteractionScheme:
                    return "AddInteractionScheme " + Key + " " + (Scheme == null ? "null" : Scheme.ToString());
                default:
                    return Type.ToString();
            }
        }

        private string KernelToString()
        {
            if (Kernel == null)
            {
                return "null";
            }
            var sb = new StringBuilder("[");
            for (int i = 0; i < Kernel.Length; i++)
            {
                if (i > 0)
                {
                    sb.Append(",");
                }
                sb.Append(Kernel[i]);
            }
            sb.Append("]");
            return sb.ToString();
        }
    }
}
