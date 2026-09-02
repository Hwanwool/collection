using AtmosphereKernel.Core.Models;
using Newtonsoft.Json;
using System.Collections.Generic;

namespace AtmosphereKernel.Console.Models
{
    /// <summary>
    /// 关卡文件模型（data/levels/&lt;关卡名&gt;.json）：
    /// 全量配置 —— 维度 / 各维度卷积核 / 地图尺寸 / 产生器注册（含交互方案）/ 元素库存池 / 顾客初始组 + 预置指令段（回放恢复预放置）。
    /// 编辑模式保存生成（level save），游玩模式加载回放（level load）；游玩模式修改不写回关卡文件。
    /// </summary>
    public class LevelFile
    {
        /// <summary>关卡名（与文件名一致，不含扩展名）。</summary>
        [JsonProperty("name")]
        public string Name { get; set; }

        /// <summary>初始标签集（维度名称列表，顺序即内核注册顺序）。</summary>
        [JsonProperty("dimensions")]
        public List<string> Dimensions { get; set; } = new List<string>();

        /// <summary>各维度卷积核（维度名 → 行优先扁平数组）；旧关卡无此字段时加载用默认 3×3 全 1 核。</summary>
        [JsonProperty("kernels")]
        public Dictionary<string, double[]> Kernels { get; set; }

        /// <summary>地图宽（列数）。</summary>
        [JsonProperty("mapWidth")]
        public int MapWidth { get; set; }

        /// <summary>地图高（行数）。</summary>
        [JsonProperty("mapHeight")]
        public int MapHeight { get; set; }

        /// <summary>产生器全量注册（含规则与交互方案，加载时直接注册不放置）。</summary>
        [JsonProperty("generators")]
        public List<GeneratorConfig> Generators { get; set; } = new List<GeneratorConfig>();

        /// <summary>元素库存池：元素类型 → 可放置额度（未放置资源；保存时 = 编辑模式库存量，板上预放置由 presetCommands 恢复不入池；加载后池 = 本字段全量，放置扣池、移除回池）。</summary>
        [JsonProperty("elements")]
        public Dictionary<string, int> Elements { get; set; } = new Dictionary<string, int>();

        /// <summary>顾客初始配置组（仅初始位置/半径/速度/初始向量，不含运行时状态；加载后顾客回初始）。</summary>
        [JsonProperty("customers")]
        public List<LevelCustomer> Customers { get; set; } = new List<LevelCustomer>();

        /// <summary>预置指令段：仅放置类变更（PlaceGenerator / AddElement），加载时逐条回放恢复预放置。</summary>
        [JsonProperty("presetCommands")]
        public List<ChangeRecord> PresetCommands { get; set; } = new List<ChangeRecord>();
    }

    /// <summary>关卡顾客初始配置（Id 唯一，游玩模式加载后回初始位置与初始向量）。</summary>
    public class LevelCustomer
    {
        /// <summary>顾客 id（与编辑模式 cust 编号一致）。</summary>
        [JsonProperty("id")]
        public string Id { get; set; }

        /// <summary>初始横坐标。</summary>
        [JsonProperty("initX")]
        public int InitX { get; set; }

        /// <summary>初始纵坐标。</summary>
        [JsonProperty("initY")]
        public int InitY { get; set; }

        /// <summary>移动搜索半径。</summary>
        [JsonProperty("radius")]
        public int Radius { get; set; }

        /// <summary>移动速度：每帧沿目标方向推进的切比雪夫距离格数。</summary>
        [JsonProperty("speed")]
        public int Speed { get; set; }

        /// <summary>初始倾向向量（加载后 Vector 与 InitVector 同值，随帧漂移、周期回正）。</summary>
        [JsonProperty("vector")]
        public Dictionary<string, float> Vector { get; set; } = new Dictionary<string, float>();
    }
}
