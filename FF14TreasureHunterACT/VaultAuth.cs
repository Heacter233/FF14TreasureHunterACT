// VaultAuth.cs
using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace FF14TreasureHunterACT
{
    /// <summary>
    /// 与服务端共享的 X-Auth-Key 生成逻辑（上传与推荐共用）。
    /// 布局：HMAC-SHA256(salt, "yyyyMMddHHmmss") 32B + 设备指纹 6B + 时间戳 14B = 52B，
    /// 再按服务端逆交织表打乱后 Base64。
    /// </summary>
    public static class VaultAuth
    {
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

        private static byte[] _fingerprint;

        /// <summary>生成 X-Auth-Key</summary>
        public static string BuildKey()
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

            // cipher[i] = raw[InverseTable[i]]，服务端用 raw[INV[i]] = cipher[i] 还原
            byte[] cipher = new byte[52];
            for (int i = 0; i < 52; i++)
                cipher[i] = raw[InverseTable[i]];

            return Convert.ToBase64String(cipher);
        }

        /// <summary>设备指纹：首次生成后持久化，保证同一机器稳定</summary>
        public static byte[] GetFingerprint()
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

        public static byte[] HexToBytes(string hex)
        {
            if (string.IsNullOrEmpty(hex) || hex.Length % 2 != 0) return new byte[0];
            var b = new byte[hex.Length / 2];
            for (int i = 0; i < b.Length; i++)
                b[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            return b;
        }

        public static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
