using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace LingServe
{
    public sealed class Vault
    {
        public const int ChunkSize = 65536;
        readonly string dir;
        readonly byte[] encKey = new byte[32];
        readonly byte[] idKey = new byte[32];
        public readonly string Chunks, Commits;

        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int cb; public IntPtr pb; }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob inData, string desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob outData);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob inData, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob outData);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr h);

        public Vault(string id)
        {
            dir = Path.Combine(Home.Vault, id);
            Chunks = Path.Combine(dir, "chunks");
            Commits = Path.Combine(dir, "commits");
            Directory.CreateDirectory(Chunks);
            Directory.CreateDirectory(Commits);
            LoadKey();
        }

        public string Dir { get { return dir; } }

        void LoadKey()
        {
            string kf = Path.Combine(dir, "key.bin");
            byte[] raw;
            if (File.Exists(kf)) raw = Unprotect(File.ReadAllBytes(kf));
            else
            {
                raw = RandomNumberGenerator.GetBytes(64);
                File.WriteAllBytes(kf, Protect(raw));
            }
            Buffer.BlockCopy(raw, 0, encKey, 0, 32);
            Buffer.BlockCopy(raw, 32, idKey, 0, 32);
        }

        static byte[] Protect(byte[] data)
        {
            var inb = new Blob { cb = data.Length, pb = Marshal.AllocHGlobal(data.Length) };
            Marshal.Copy(data, 0, inb.pb, data.Length);
            try
            {
                Blob outb;
                if (!CryptProtectData(ref inb, "LingServe vault key", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outb))
                    throw new CryptographicException("DPAPI protect failed");
                byte[] r = new byte[outb.cb];
                Marshal.Copy(outb.pb, r, 0, outb.cb);
                LocalFree(outb.pb);
                return r;
            }
            finally { Marshal.FreeHGlobal(inb.pb); }
        }

        static byte[] Unprotect(byte[] data)
        {
            var inb = new Blob { cb = data.Length, pb = Marshal.AllocHGlobal(data.Length) };
            Marshal.Copy(data, 0, inb.pb, data.Length);
            try
            {
                Blob outb;
                if (!CryptUnprotectData(ref inb, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outb))
                    throw new CryptographicException("DPAPI unprotect failed (vault belongs to another Windows user)");
                byte[] r = new byte[outb.cb];
                Marshal.Copy(outb.pb, r, 0, outb.cb);
                LocalFree(outb.pb);
                return r;
            }
            finally { Marshal.FreeHGlobal(inb.pb); }
        }

        public string ChunkId(byte[] data, int len)
        {
            using (var h = new HMACSHA256(idKey))
                return U.Hex(h.ComputeHash(data, 0, len));
        }

        string ChunkPath(string id) { return Path.Combine(Chunks, id.Substring(0, 2), id + ".blob"); }

        public bool HasChunk(string id) { return File.Exists(ChunkPath(id)); }

        public long PutChunk(string id, byte[] data, int len)
        {
            string p = ChunkPath(id);
            if (File.Exists(p)) return 0;
            Directory.CreateDirectory(Path.GetDirectoryName(p));
            byte[] sealedBytes = Seal(data, len, true);
            string tmp = p + "." + Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllBytes(tmp, sealedBytes);
            File.Move(tmp, p, true);
            return sealedBytes.Length;
        }

        public byte[] GetChunk(string id)
        {
            return Open(File.ReadAllBytes(ChunkPath(id)), true);
        }

        public void DeleteChunk(string id)
        {
            try { File.Delete(ChunkPath(id)); } catch (Exception) { }
        }

        public IEnumerable<string> AllChunkIds()
        {
            foreach (string sub in Directory.GetDirectories(Chunks))
                foreach (string f in Directory.GetFiles(sub, "*.blob"))
                    yield return Path.GetFileNameWithoutExtension(f);
        }

        public long ChunkFileSize(string id)
        {
            try { return new FileInfo(ChunkPath(id)).Length; } catch (Exception) { return 0; }
        }

        public long TotalBytes()
        {
            long n = 0;
            try
            {
                foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    n += new FileInfo(f).Length;
            }
            catch (Exception) { }
            return n;
        }

        byte[] Seal(byte[] data, int len, bool compress)
        {
            byte[] payload;
            byte flag = 0;
            if (compress && len >= 128)
            {
                using (var ms = new MemoryStream())
                {
                    using (var ds = new DeflateStream(ms, CompressionLevel.Fastest, true)) ds.Write(data, 0, len);
                    if (ms.Length < len) { payload = ms.ToArray(); flag = 1; }
                    else { payload = new byte[len]; Buffer.BlockCopy(data, 0, payload, 0, len); }
                }
            }
            else { payload = new byte[len]; Buffer.BlockCopy(data, 0, payload, 0, len); }
            byte[] plain = new byte[payload.Length + 1];
            plain[0] = flag;
            Buffer.BlockCopy(payload, 0, plain, 1, payload.Length);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] ct = new byte[plain.Length];
            using (var aes = new AesGcm(encKey, 16)) aes.Encrypt(nonce, plain, ct, tag);
            byte[] r = new byte[12 + 16 + ct.Length];
            Buffer.BlockCopy(nonce, 0, r, 0, 12);
            Buffer.BlockCopy(tag, 0, r, 12, 16);
            Buffer.BlockCopy(ct, 0, r, 28, ct.Length);
            return r;
        }

        byte[] Open(byte[] blob, bool compressed)
        {
            byte[] nonce = new byte[12], tag = new byte[16], ct = new byte[blob.Length - 28], plain = new byte[blob.Length - 28];
            Buffer.BlockCopy(blob, 0, nonce, 0, 12);
            Buffer.BlockCopy(blob, 12, tag, 0, 16);
            Buffer.BlockCopy(blob, 28, ct, 0, ct.Length);
            using (var aes = new AesGcm(encKey, 16)) aes.Decrypt(nonce, ct, tag, plain);
            if (plain[0] == 0) { byte[] r = new byte[plain.Length - 1]; Buffer.BlockCopy(plain, 1, r, 0, r.Length); return r; }
            using (var src = new MemoryStream(plain, 1, plain.Length - 1))
            using (var ds = new DeflateStream(src, CompressionMode.Decompress))
            using (var o = new MemoryStream()) { ds.CopyTo(o); return o.ToArray(); }
        }

        public void WriteSealedText(string path, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, Seal(b, b.Length, true));
            File.Move(tmp, path, true);
        }

        public string ReadSealedText(string path)
        {
            return Encoding.UTF8.GetString(Open(File.ReadAllBytes(path), true));
        }
    }
}
