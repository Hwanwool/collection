using Newtonsoft.Json;
using System.Collections.Generic;

namespace AtmosphereKernel.Core.Models
{
    /// <summary>
    /// 内核操作返回结果：Success + Message，不吞异常、以显式结果返回错误。
    /// </summary>
    public class KernelResult
    {
        /// <summary>是否成功。</summary>
        [JsonProperty("success")]
        public bool Success { get; set; }

        /// <summary>结果描述（错误时携带错误信息）。</summary>
        [JsonProperty("message")]
        public string Message { get; set; }

        public static KernelResult Ok(string message = "")
        {
            return new KernelResult { Success = true, Message = message };
        }

        public static KernelResult Fail(string message)
        {
            return new KernelResult { Success = false, Message = message };
        }

        public override string ToString()
        {
            return (Success ? "[OK] " : "[FAIL] ") + Message;
        }
    }

    /// <summary>
    /// 携带返回数据的泛型内核操作结果。
    /// </summary>
    public class KernelResult<T> : KernelResult
    {
        /// <summary>返回数据。</summary>
        public T Data { get; set; }

        public static KernelResult<T> Ok(T data, string message = "")
        {
            return new KernelResult<T> { Success = true, Data = data, Message = message };
        }

        public static new KernelResult<T> Fail(string message)
        {
            return new KernelResult<T> { Success = false, Message = message };
        }
    }
}
