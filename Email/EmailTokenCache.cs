using System;
using System.IO;
using DaleGhent.NINA.GroundStation.Utilities;
using System.Threading;
using System.Threading.Tasks;

namespace DaleGhent.NINA.GroundStation.Email {
    internal sealed class EmailTokenCache {
        private readonly string path;

        internal EmailTokenCache(string root, Guid profile, EmailProvider provider, Guid cacheId) {
            path = Path.Combine(root, "EmailTokens", profile.ToString("N"), provider.ToString(), cacheId.ToString("N"));
        }

        internal bool Exists => File.Exists(path);

        // Multiple NINA processes may run as the same Windows user. Hold the lease across
        // read, refresh and replace so a rotated refresh token cannot be overwritten.
        internal async Task<FileStream> LockAsync(CancellationToken ct) {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            while (true) {
                ct.ThrowIfCancellationRequested();
                try {
                    return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                        FileShare.None, 1, FileOptions.DeleteOnClose);
                } catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }

        internal byte[] Read() => Security.Unprotect(File.ReadAllBytes(path));

        internal void Write(byte[] data) {
            var encrypted = Security.Protect(data);
            var temp = path + "." + Guid.NewGuid().ToString("N");
            try {
                File.WriteAllBytes(temp, encrypted);
                File.Move(temp, path, true);
            } finally {
                File.Delete(temp);
            }
        }

        internal void Delete() => File.Delete(path);
    }
}
