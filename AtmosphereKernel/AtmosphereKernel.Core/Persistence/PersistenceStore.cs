using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AtmosphereKernel.Core.Models;

namespace AtmosphereKernel.Core.Persistence
{
    /// <summary>
    /// 持久化存储（变更日志 + 产生器配置分流模式）：
    /// - data/config.json：初始标签集、地图尺寸、初始产生器配置（静态初始配置，不写入日志）；
    ///   帧提交中的 RegisterGenerator 变更读-改-写追加到此文件（按 id 存在替换/不存在追加）
    /// - data/log.jsonl：每帧提交的变更批次追加一行 JSON 数组（运行态变更，不含 RegisterGenerator）
    ///   日志最早一段可标注为预设段（#PRESET_END# 标记行之前），reset 保留预设段自动重放。
    /// 启动流程：读 config.json 初始化（含运行态追加的产生器）→ 重放 log.jsonl（跳过标记行与
    /// RegisterGenerator / AddInteractionScheme 记录）恢复运行态 → 推进一帧生成氛围图。
    /// </summary>
    public class PersistenceStore
    {
        static PersistenceStore()
        {
            // netstandard2.0 默认无系统代码页，注册后 GBK 可用（老版 GBK 数据文件兼容读取）
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        /// <summary>读取 JSON 数据文件：BOM 优先；无 BOM 尝试严格 UTF8，失败回退 GBK（兼容老版 GBK 编码数据文件）。</summary>
        internal static string ReadJsonText(string path)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            }
            try { return new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { }
            return Encoding.GetEncoding("GBK").GetString(bytes);
        }

        private readonly string _directory;
        private readonly string _configPath;
        private readonly string _logPath;
        private readonly object _lock = new object();

        public string ConfigPath { get { return _configPath; } }
        public string LogPath { get { return _logPath; } }

        public PersistenceStore(string directory)
        {
            _directory = directory;
            _configPath = Path.Combine(directory, "config.json");
            _logPath = Path.Combine(directory, "log.jsonl");
        }

        /// <summary>启动加载：config 初始化 + 日志重放，返回已生成氛围图的内核（已挂接帧提交写日志）。</summary>
        public KernelResult<AtmosphereKernelCore> Load()
        {
            if (!File.Exists(_configPath))
            {
                return KernelResult<AtmosphereKernelCore>.Fail("配置文件不存在: " + _configPath);
            }

            KernelConfig config;
            try
            {
                config = JsonConvert.DeserializeObject<KernelConfig>(ReadJsonText(_configPath));
            }
            catch (Exception e)
            {
                return KernelResult<AtmosphereKernelCore>.Fail("config.json 解析失败: " + e.Message);
            }
            if (config == null)
            {
                return KernelResult<AtmosphereKernelCore>.Fail("config.json 内容为空");
            }

            AtmosphereKernelCore kernel;
            try
            {
                kernel = new AtmosphereKernelCore(config.MapWidth, config.MapHeight);
            }
            catch (ArgumentException e)
            {
                return KernelResult<AtmosphereKernelCore>.Fail(e.Message);
            }

            var boot = kernel.Bootstrap(config);
            if (!boot.Success)
            {
                return KernelResult<AtmosphereKernelCore>.Fail("config.json 初始化失败: " + boot.Message);
            }

            if (File.Exists(_logPath))
            {
                string[] lines = File.ReadAllLines(_logPath);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#")) { continue; }  // 跳过空行与段标记/注释行
                    try
                    {
                        var frame = JsonConvert.DeserializeObject<List<ChangeRecord>>(line);
                        // 重放跳过 RegisterGenerator / AddInteractionScheme：产生器与方案状态已由 config.json 提供（帧提交分流写入），避免重复追加
                        var replayFrame = new List<ChangeRecord>();
                        foreach (ChangeRecord c in frame)
                        {
                            if (c.Type == ChangeType.RegisterGenerator || c.Type == ChangeType.AddInteractionScheme) { continue; }
                            replayFrame.Add(c);
                        }
                        if (replayFrame.Count == 0) { continue; }
                        var replay = kernel.ReplayFrame(replayFrame);
                        if (!replay.Success)
                        {
                            return KernelResult<AtmosphereKernelCore>.Fail("log.jsonl 第 " + (i + 1) + " 行重放失败: " + replay.Message);
                        }
                    }
                    catch (Exception e)
                    {
                        return KernelResult<AtmosphereKernelCore>.Fail("log.jsonl 第 " + (i + 1) + " 行解析失败: " + e.Message);
                    }
                }
            }

            // 生成当前氛围图（此时尚未挂接日志回调，空帧不会写入日志）
            kernel.EnterNextFrame();

            // 挂接帧提交 → 追加写入变更日志
            kernel.OnFrameCommitted += OnFrameCommitted;
            return KernelResult<AtmosphereKernelCore>.Ok(kernel);
        }

        /// <summary>确保 data 目录存在（写入 config.json 前调用）。</summary>
        public void EnsureDirectory()
        {
            Directory.CreateDirectory(_directory);
        }

        /// <summary>写入初始配置（覆盖）。</summary>
        public void WriteConfig(KernelConfig config)
        {
            EnsureDirectory();
            File.WriteAllText(_configPath, JsonConvert.SerializeObject(config, Formatting.Indented));
        }

        private void OnFrameCommitted(List<ChangeRecord> committed)
        {
            if (committed == null || committed.Count == 0) { return; }
            lock (_lock)
            {
                EnsureDirectory();
                // 分流：RegisterGenerator / AddInteractionScheme 读-改-写 config.json；其余变更追加写入 log.jsonl
                var logRecords = new List<ChangeRecord>();
                foreach (ChangeRecord c in committed)
                {
                    if (c.Type == ChangeType.RegisterGenerator)
                    {
                        AppendGeneratorToConfig(c.Config);
                    }
                    else if (c.Type == ChangeType.AddInteractionScheme)
                    {
                        AppendSchemeToConfig(c.Key, c.Scheme);
                    }
                    else
                    {
                        logRecords.Add(c);
                    }
                }
                if (logRecords.Count > 0)
                {
                    string json = JsonConvert.SerializeObject(logRecords, Formatting.None);
                    File.AppendAllText(_logPath, json + Environment.NewLine);
                }
            }
        }

        /// <summary>读-改-写 config.json：产生器按 id 存在则替换、不存在则追加（保留其余字段不变）。</summary>
        private void AppendGeneratorToConfig(GeneratorConfig generator)
        {
            if (generator == null) { throw new ArgumentException("RegisterGenerator 缺少产生器配置"); }
            KernelConfig config = ReadConfig();
            int idx = -1;
            for (int i = 0; i < config.Generators.Count; i++)
            {
                if (config.Generators[i].Id == generator.Id) { idx = i; break; }
            }
            if (idx >= 0) { config.Generators[idx] = generator; }
            else { config.Generators.Add(generator); }
            File.WriteAllText(_configPath, JsonConvert.SerializeObject(config, Formatting.Indented));
        }

        /// <summary>读-改-写 config.json：为指定产生器追加交互方案（产生器不存在时抛异常）。</summary>
        private void AppendSchemeToConfig(string id, InteractionScheme scheme)
        {
            if (scheme == null) { throw new ArgumentException("AddInteractionScheme 缺少交互方案"); }
            KernelConfig config = ReadConfig();
            for (int i = 0; i < config.Generators.Count; i++)
            {
                if (config.Generators[i].Id == id)
                {
                    config.Generators[i].Interactions.Add(scheme);
                    File.WriteAllText(_configPath, JsonConvert.SerializeObject(config, Formatting.Indented));
                    return;
                }
            }
            throw new InvalidOperationException("config.json 中不存在产生器: " + id);
        }

        /// <summary>读取 config.json（解析失败抛异常，由调用方处理）。</summary>
        private KernelConfig ReadConfig()
        {
            KernelConfig config = JsonConvert.DeserializeObject<KernelConfig>(ReadJsonText(_configPath));
            if (config == null) { throw new InvalidOperationException("config.json 内容为空"); }
            // 旧版 config 方案缺 id：按序号补齐，保证会话内方案标识稳定
            AtmosphereKernelCore.EnsureSchemeIds(config.Generators);
            return config;
        }
    }
}
