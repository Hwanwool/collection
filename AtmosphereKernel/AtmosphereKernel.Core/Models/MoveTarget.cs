namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 顾客移动目标计算结果（API-3 ComputeMoveTarget 返回值）。
    /// </summary>
    public class MoveTarget
    {
        /// <summary>目标格横坐标。</summary>
        public int X { get; set; }

        /// <summary>目标格纵坐标。</summary>
        public int Y { get; set; }

        /// <summary>目标格的点积分值（调试参考，多个最大时随机取一）。</summary>
        public double Score { get; set; }

        public override string ToString()
        {
            return "(" + X + "," + Y + ") 点积=" + Score.ToString("0.###");
        }
    }
}
