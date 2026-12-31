using System;
using System.Security.Cryptography;
using System.Collections.Generic;

namespace Warlords.Launcher;

internal static class CatalogKeys
{
    // Offline build input only. Provision separately for Main and DEV as documented.
    // Public Main and DEV identities only. No launcher signing key fallback.
    internal sealed record Pin(string Lane, string ModulusBase64, long FirstSequence, long LastSequence);
    private static readonly Pin[] Pins = [new("Main", "16eP8ZFROfePHUTNsHgjROU+m5LklavqEfgaDH4zsPnCCWDP3Vp7qi1YfHiAOmRwif/kk9TWY+nk6OgqSo77FgeHEHdlvoS3rutz30duU4RaK/E22xVgqHI3c1oJIJoWdS8JrCqLU8RtBYzwO8eDAl81zy7seJHt0Qngl4dTb9ykqzGH2zltweRaSML4yfQXi0XpogrmsDhUEa30ZWZJgXPbCYZoClcr+cIKK5eRfYu+yodtDfPegpOzn3X6qpHdzNvEac5Rnb4BqAZYCWY4LGU2P7Lo+eeC2pt5u7jTVI76B69QLXIHHqyfHOHvWhTsMJJxB00EhRe5w3K7z181cb5YOmDXBhSGPvOhLZtP5rjsE4PzemY2gxTfui2CqJyD2AO80rC61mKm8JjY1LSWh8+oGtmtz+9HAFWhiCM1kKpZZQc3O5jv2Cl4G+sRZA4TD2qhOTCKTgGjxjcEGKyOkZN6ArQvWELkRhQmLyM+4COOBzzYYe78aOaWpqwlfCBJ", 1L, 4102444800000L), new("DEV", "4lLUZytXL+ANnAKuNfVBrMF6spL9y8gaoBwrGGdxdsqSO5CKiornPU/Csnqw+Xjed2V++tK1fL8Sv+QgmlLJ9INUZxbFqJuys6XSJmFSfmQKb9gycVbADMFxVVfCmqjkJBXLND9LWBul1Zen9uV67LFAndyr0h/E7JD4EwSq0iiuyLwvaTrNKA7SbqgpdNZDa1RZE4XUXbMrgS6E5s0j34PpGEAS6rBDWR0o5ayinF3lIlqPKDzchrJCwbbhEwt3nJzVelmNZUnNTYmuAbDmV0OwtRp1bqjRKXmUNimB+Kl3zyVeipxp3KZTU3WZZmeNCdoYHJ7nKR+ltz7qLX711xN9ptG8ORzr/bBxtRwNdN7GbNBFMHSr4t5299v8o1R/t4ofv+DXRgP3Y8npMo9CJ3GnUQOQcRlFaxqDS3Zi+2aRSFHBUxg/xtX6UauwUKJtud1r6HQHe+y8RlBmVMVR857lUoyCkbONVNb7KeguMm+i6u2uFA0toY+D5GhyHbeV", 1L, 4102444800000L)];

    internal static byte[] Resolve(string lane, string id, long sequence)
    {
        using var sha = SHA256.Create();
        var unique = new HashSet<string>(StringComparer.Ordinal)
        {
            Convert.ToBase64String(Convert.FromBase64String(Profile.LauncherUpdateKeyModulus))
        };
        byte[]? selected = null;
        foreach (var pin in Pins)
        {
            byte[] modulus = Convert.FromBase64String(pin.ModulusBase64);
            if (pin.Lane is not ("Main" or "DEV" or "Local") || pin.FirstSequence <= 0 || pin.FirstSequence > pin.LastSequence
                || modulus.Length is not (384 or 512) || modulus[0] < 128 || (modulus[modulus.Length - 1] & 1) == 0
                || Convert.ToBase64String(modulus) != pin.ModulusBase64 || !unique.Add(pin.ModulusBase64))
                throw new CryptographicException("Invalid catalog key configuration.");
            if (pin.Lane == lane && sequence >= pin.FirstSequence && sequence <= pin.LastSequence
                && Net48.ToHex(sha.ComputeHash(modulus)).ToLowerInvariant() == id)
                selected = modulus;
        }
        if (selected != null) return selected;
        throw new CryptographicException("No authorized catalog signing key for this channel and release. Check for a launcher update.");
    }
}
