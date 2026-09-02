namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 顾客倾向向量 R（API-3 ComputeMoveTarget 输入）。
    /// 由外部字典转换而来：按维度注册顺序排列为内部数组，缺失维度补 0，
    /// 负值表示对该氛围维度的回避（点积时惩罚对应氛围）。
    /// </summary>
    public class CustomerVector
    {
        /// <summary>按维度注册顺序排列的内部数组（缺失维度已补 0）。</summary>
        public double[] Array { get; private set; }

        public CustomerVector(double[] array)
        {
            Array = array;
        }
    }
}
