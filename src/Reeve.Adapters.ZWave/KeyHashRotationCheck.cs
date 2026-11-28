using System.Security.Cryptography;
using System.Text;

namespace Reeve.Adapters.ZWave;

internal static class KeyHashRotationCheck
{
    public static void Check(ZWaveAdapterOptions options, ILogger logger)
    {
        if (!options.NetworkKeysConfigured)
        {
            return;
        }

        var currentHash = ComputeHash(options);
        string? previousHash = null;
        try
        {
            if (File.Exists(options.KeyHashStateFile))
            {
                previousHash = File.ReadAllText(options.KeyHashStateFile).Trim();
            }
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Unable to read key hash state file {Path}", options.KeyHashStateFile);
        }

        if (previousHash is not null && previousHash != currentHash)
        {
            logger.LogWarning("keys_changed_requires_reinclude — Z-Wave network keys rotated; every securely-included node must be re-included");
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(options.KeyHashStateFile) ?? "/var/lib/zwave-js");
            File.WriteAllText(options.KeyHashStateFile, currentHash);
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Unable to persist key hash state to {Path}", options.KeyHashStateFile);
        }
    }

    private static string ComputeHash(ZWaveAdapterOptions options)
    {
        var sb = new StringBuilder();
        sb.Append(options.NetworkKeyS0 ?? string.Empty).Append('|');
        sb.Append(options.NetworkKeyS2Unauthenticated ?? string.Empty).Append('|');
        sb.Append(options.NetworkKeyS2Authenticated ?? string.Empty).Append('|');
        sb.Append(options.NetworkKeyS2AccessControl ?? string.Empty);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }
}
