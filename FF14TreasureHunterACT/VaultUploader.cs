// VaultUploader.cs
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FF14TreasureHunterACT
{
    /// <summary>上传结果</summary>
    public class VaultUploadResult
    {
        public bool Ok;
        public bool Duplicate;
        public int Status;
        public string Message = "";
    }

    /// <summary>
    /// 宝物库数据上传器（schema 2）。
    ///
    /// 协议与服务端 upload.php 一致：
    ///   POST https://heikadi.top/FF14ds/WBKJ/deep/upload.php
    ///   Header: X-Auth-Key = Base64(interleave(HMAC-SHA256(salt,ts) 32B + fp 6B + ts 14B))
    ///   限频：两次上传间隔 >= 1200ms（服务端按设备 1 秒）
    ///
    /// 失败入持久化队列，最多保留 200 条，可手动重试。
    /// </summary>
    public class VaultUploader
    {
        private const string UploadUrl = "https://heikadi.top/FF14ds/WBKJ/deep/upload.php";

        private const string SaltHex = "7d2b6e5d4ecc7a8b9c7abecfd03c2faa";

        private static readonly int[] InverseTable = new int[]
        {
            43, 13, 32, 5, 26, 1, 46, 20, 9, 37,
            28, 16, 0, 35, 7, 22, 30, 11, 39, 18,
            47, 3, 24, 33, 41, 14, 45, 27, 49, 6,
            21, 38, 51, 29, 10, 42, 17, 50, 2, 25,
            34, 8, 15, 44, 19, 48, 36, 4, 23, 31,
            12, 40
        };

        private const int UploadTimeoutMs = 15000;
        private const int UploadMinGapMs = 1200;
        private const int MaxPending = 200;

        private readonly object _sync = new object();
        private DateTime _lastUploadUtc = DateTime.MinValue;
        private readonly string _pendingPath;
        private readonly List<string> _pending = new List<string>();

        public string LastError { get; private set; } = "";

        public VaultUploader(string pendingPath)
        {
            _pendingPath = pendingPath;
            LoadPending();
        }

        public int PendingCount
        {
            get { lock (_sync) { return _pending.Count; } }
        }

        /// <summary>上传一条任务 JSON</summary>
        public VaultUploadResult Upload(string json)
        {
            if (string.IsNullOrEmpty(json))
                return new VaultUploadResult { Ok = false, Message = "空数据" };

            var result = SendOne(json);

            if (result.Ok)
            {
                RemovePending(json);
            }
            else
            {
                AddPending(json);
                LastError = result.Message ?? "";
            }
            return result;
        }

        /// <summary>重试队列；返回成功条数</summary>
        public int RetryPending(Action<string> log)
        {
            List<string> snapshot;
            lock (_sync) { snapshot = new List<string>(_pending); }
            if (snapshot.Count == 0) return 0;

            int ok = 0;
            foreach (var body in snapshot)
            {
                var r = SendOne(body);
                if (r.Ok)
                {
                    RemovePending(body);
                    ok++;
                }
                else
                {
                    log?.Invoke("[上传] 重试失败：" + r.Message);
                    break;   // 网络级失败，停止本轮
                }
            }
            log?.Invoke($"[上传] 重试完成，成功 {ok} 条，剩余 {PendingCount} 条");
            return ok;
        }

        private VaultUploadResult SendOne(string body)
        {
            var outcome = new VaultUploadResult();

            lock (_sync)
            {
                var gap = (DateTime.UtcNow - _lastUploadUtc).TotalMilliseconds;
                if (gap >= 0 && gap < UploadMinGapMs)
                {
                    int wait = UploadMinGapMs - (int)gap;
                    if (wait > 0) System.Threading.Thread.Sleep(wait);
                }

                string authKey = BuildAuthKey();
                _lastUploadUtc = DateTime.UtcNow;

                try
                {
                    var request = (HttpWebRequest)WebRequest.Create(UploadUrl);
                    request.Method = "POST";
                    request.ContentType = "application/json; charset=utf-8";
                    request.Accept = "application/json";
                    request.UserAgent = PluginInfo.UserAgent;
                    request.Timeout = UploadTimeoutMs;
                    request.ReadWriteTimeout = UploadTimeoutMs;
                    request.Headers["X-Auth-Key"] = authKey;

                    byte[] payload = Encoding.UTF8.GetBytes(body);
                    request.ContentLength = payload.Length;

                    using (Stream stream = request.GetRequestStream())
                        stream.Write(payload, 0, payload.Length);

                    int status;
                    string text;
                    try
                    {
                        using (var response = (HttpWebResponse)request.GetResponse())
                        using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                        {
                            status = (int)response.StatusCode;
                            text = reader.ReadToEnd();
                        }
                    }
                    catch (WebException ex)
                    {
                        var errResp = ex.Response as HttpWebResponse;
                        if (errResp == null) throw;
                        using (errResp)
                        using (var reader = new StreamReader(errResp.GetResponseStream(), Encoding.UTF8))
                        {
                            status = (int)errResp.StatusCode;
                            text = reader.ReadToEnd();
                        }
                    }

                    outcome.Status = status;
                    outcome.Message = text ?? "";
                    outcome.Ok = status == 200;
                    outcome.Duplicate = outcome.Ok &&
                        (text ?? "").IndexOf("duplicate", StringComparison.OrdinalIgnoreCase) >= 0;
                }
                catch (Exception ex)
                {
                    outcome.Ok = false;
                    outcome.Status = 0;
                    outcome.Message = ex.Message;
                }
            }

            return outcome;
        }

        /// <summary>按服务端协议生成 X-Auth-Key</summary>
        private static string BuildAuthKey()
        {
            string timeStr = DateTime.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

            byte[] salt = HexToBytes(SaltHex);
            byte[] realKey;
            using (var hmac = new HMACSHA256(salt))
                realKey = hmac.ComputeHash(Encoding.ASCII.GetBytes(timeStr));

            byte[] fingerprint = GetFingerprint();

            byte[] raw = new byte[52];
            Buffer.BlockCopy(realKey, 0, raw, 0, 32);
            Buffer.BlockCopy(fingerprint, 0, raw, 32, 6);
            Buffer.BlockCopy(Encoding.ASCII.GetBytes(timeStr), 0, raw, 38, 14);

            byte[] cipher = new byte[52];
            for (int i = 0; i < 52; i++)
                cipher[i] = raw[InverseTable[i]];

            return Convert.ToBase64String(cipher);
        }

        /// <summary>设备指纹：首次生成后持久化，保证同一机器稳定</summary>
        private static byte[] _fingerprint;

        private static byte[] GetFingerprint()
        {
            if (_fingerprint != null) return _fingerprint;

            try
            {
                string p = Path.Combine(ConfigManager.ConfigDir, "device_fp.txt");
                if (File.Exists(p))
                {
                    string hex = File.ReadAllText(p, Encoding.UTF8).Trim();
                    if (hex.Length == 12)
                    {
                        var b = HexToBytes(hex);
                        if (b.Length == 6) { _fingerprint = b; return b; }
                    }
                }

                var fp = new byte[6];
                using (var rng = RandomNumberGenerator.Create())
                    rng.GetBytes(fp);

                try
                {
                    Directory.CreateDirectory(ConfigManager.ConfigDir);
                    File.WriteAllText(p, ToHex(fp), Encoding.UTF8);
                }
                catch { }

                _fingerprint = fp;
                return fp;
            }
            catch
            {
                var fp = new byte[6] { 1, 2, 3, 4, 5, 6 };
                _fingerprint = fp;
                return fp;
            }
        }

        // ---------- 待上传队列 ----------
        private void LoadPending()
        {
            try
            {
                if (!File.Exists(_pendingPath)) return;
                var json = File.ReadAllText(_pendingPath, Encoding.UTF8);
                var arr = JArray.Parse(json);
                lock (_sync)
                {
                    _pending.Clear();
                    foreach (var it in arr)
                    {
                        var s = it.ToString();
                        if (!string.IsNullOrEmpty(s)) _pending.Add(s);
                        if (_pending.Count >= MaxPending) break;
                    }
                }
            }
            catch { }
        }

        private void AddPending(string body)
        {
            lock (_sync)
            {
                if (_pending.Contains(body)) return;
                _pending.Add(body);
                while (_pending.Count > MaxPending) _pending.RemoveAt(0);
                SavePendingLocked();
            }
        }

        private void RemovePending(string body)
        {
            lock (_sync)
            {
                if (!_pending.Remove(body)) return;
                SavePendingLocked();
            }
        }

        private void SavePendingLocked()
        {
            try
            {
                var arr = new JArray();
                foreach (var s in _pending) arr.Add(s);
                Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath));
                File.WriteAllText(_pendingPath, arr.ToString(Formatting.None), Encoding.UTF8);
            }
            catch { }
        }

        // ---------- 工具 ----------
        private static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return new byte[0];
            var b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
