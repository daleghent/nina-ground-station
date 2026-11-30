#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using System;
using System.Security.Cryptography;
using System.Text;

namespace DaleGhent.NINA.GroundStation.Utilities {

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Interoperability", "CA1416:Validate platform compatibility", Justification = "NINA is currently Windows-only")]
    public class Security {
        internal static byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        internal static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);

        public static string Encrypt(string secret) {
            if (string.IsNullOrEmpty(secret)) {
                return string.Empty;
            }

            byte[] secretBytes = Encoding.UTF8.GetBytes(secret);
            byte[] cipherBytes = Protect(secretBytes);

            return Convert.ToBase64String(cipherBytes);
        }

        public static string Decrypt(string cipher) {
            if (string.IsNullOrEmpty(cipher)) {
                return string.Empty;
            }

            try {
                byte[] cipherBytes = Convert.FromBase64String(cipher);
                byte[] passwordBytes = Unprotect(cipherBytes);

                return Encoding.UTF8.GetString(passwordBytes);
            } catch {
                return string.Empty;
            }
        }
    }
}
