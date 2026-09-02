using MathNet.Numerics.LinearAlgebra;
using System;

namespace AtmosphereKernel.Core.Matrix
{
    /// <summary>
    /// 矩阵运算与卷积引擎（基于 MathNet.Numerics，纯 CPU 计算）。
    /// </summary>
    public static class MatrixOps
    {
        /// <summary>
        /// 对输入矩阵执行零填充卷积（same 卷积）：
        /// 输出尺寸与输入一致，边界外按 0 处理（氛围不扩散出地图外）。
        /// 卷积核必须为奇数尺寸正方形矩阵（3×3、5×5…）。
        /// </summary>
        public static Matrix<double> Convolve(Matrix<double> input, Matrix<double> kernel)
        {
            if (kernel == null)
            {
                throw new ArgumentNullException(nameof(kernel));
            }
            if (kernel.RowCount != kernel.ColumnCount)
            {
                throw new ArgumentException("卷积核必须为正方形矩阵。", nameof(kernel));
            }
            int k = kernel.RowCount;
            if (k % 2 == 0)
            {
                throw new ArgumentException("卷积核尺寸必须为奇数（3×3、5×5…）。", nameof(kernel));
            }

            int rows = input.RowCount;
            int cols = input.ColumnCount;
            int half = k / 2;
            var output = Matrix<double>.Build.Dense(rows, cols);

            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    double sum = 0.0;
                    for (int kr = 0; kr < k; kr++)
                    {
                        int ir = r - half + kr;
                        if (ir < 0 || ir >= rows)
                        {
                            continue; // 零填充：界外按 0 处理
                        }
                        for (int kc = 0; kc < k; kc++)
                        {
                            int ic = c - half + kc;
                            if (ic < 0 || ic >= cols)
                            {
                                continue; // 零填充：界外按 0 处理
                            }
                            sum += input[ir, ic] * kernel[kr, kc];
                        }
                    }
                    output[r, c] = sum;
                }
            }
            return output;
        }

        /// <summary>
        /// 创建 n×n 全 1 卷积核（默认核，n 为奇数，默认 3）。
        /// </summary>
        public static Matrix<double> OnesKernel(int n = 3)
        {
            if (n <= 0 || n % 2 == 0)
            {
                throw new ArgumentException("卷积核尺寸必须为正奇数。", nameof(n));
            }
            return Matrix<double>.Build.Dense(n, n, 1.0);
        }

        /// <summary>
        /// 由行优先扁平数组构建卷积核（长度必须为奇数平方数）。
        /// </summary>
        public static Matrix<double> KernelFromArray(double[] flat)
        {
            if (flat == null)
            {
                throw new ArgumentNullException(nameof(flat));
            }
            int n = (int)Math.Sqrt(flat.Length);
            if (n * n != flat.Length || n % 2 == 0)
            {
                throw new ArgumentException("卷积核扁平数组长度必须为奇数平方数（9、25…）。", nameof(flat));
            }
            var kernel = Matrix<double>.Build.Dense(n, n);
            for (int i = 0; i < flat.Length; i++)
            {
                kernel[i / n, i % n] = flat[i];
            }
            return kernel;
        }

        /// <summary>
        /// 将 float[,]（API 返回类型）转换为 MathNet 矩阵用于计算。
        /// </summary>
        public static Matrix<double> ToMatrix(float[,] data)
        {
            int rows = data.GetLength(0);
            int cols = data.GetLength(1);
            var m = Matrix<double>.Build.Dense(rows, cols);
            for (int r = 0; r < rows; r++)
            {
                for (int c = 0; c < cols; c++)
                {
                    m[r, c] = data[r, c];
                }
            }
            return m;
        }

        /// <summary>
        /// 将 MathNet 矩阵转换为 float[,]（API 返回类型）。
        /// </summary>
        public static float[,] ToFloatArray(Matrix<double> m)
        {
            var a = new float[m.RowCount, m.ColumnCount];
            for (int r = 0; r < m.RowCount; r++)
            {
                for (int c = 0; c < m.ColumnCount; c++)
                {
                    a[r, c] = (float)m[r, c];
                }
            }
            return a;
        }
    }
}
