using Newtonsoft.Json;
using System.Collections.Generic;

namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 内核启动配置文件模型（data/config.json）：
    /// 初始标签集、地图尺寸、启动时预注册的产生器配置、各维度卷积核（关卡恢复用）。
    /// </summary>
    public class KernelConfig
    {
        /// <summary>初始标签集（维度名称列表），如 拥挤/奢靡/纵饮/情色。</summary>
        [JsonProperty("dimensions")]
        public List<string> Dimensions { get; set; } = new List<string>();

        /// <summary>各维度卷积核（维度名 → 行优先扁平数组）；缺省维度用默认 3×3 全 1 核。</summary>
        [JsonProperty("kernels")]
        public Dictionary<string, double[]> Kernels { get; set; }

        /// <summary>地图宽（列数）。</summary>
        [JsonProperty("mapWidth")]
        public int MapWidth { get; set; } = 50;

        /// <summary>地图高（行数）。</summary>
        [JsonProperty("mapHeight")]
        public int MapHeight { get; set; } = 50;

        /// <summary>启动时预注册的产生器配置列表（仅注册定义，不放置）。</summary>
        [JsonProperty("generators")]
        public List<GeneratorConfig> Generators { get; set; } = new List<GeneratorConfig>();
    }
}
