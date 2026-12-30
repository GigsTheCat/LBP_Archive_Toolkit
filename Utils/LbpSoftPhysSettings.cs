using System;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace LbpArchiveToolkit.Utils
{
    /// <summary>
    /// Parsed LittleBigPlanet <c>SETTINGS_SOFT_PHYS</c> (<c>.sph</c> / <c>SSPt</c>) text resource.
    /// </summary>
    public sealed record LbpSoftPhysSettings(
        Vector3 Damping,
        Vector3 CollideDamping,
        Vector3 Force,
        Vector3 Wind,
        float WindStrength,
        Vector3 WindScale,
        float WindFrequency,
        float BoundingBoxMultiplier,
        int SpringIterations)
    {
        public bool HasWind => WindStrength > 0.01f && Wind.LengthSquared() > 1e-4f;

        public static LbpSoftPhysSettings? TryParse(byte[]? rawBytes)
        {
            if (rawBytes == null || rawBytes.Length < 4)
                return null;

            string text;
            if (rawBytes[0] == (byte)'S' && rawBytes[1] == (byte)'S' && rawBytes[2] == (byte)'P' && rawBytes[3] == (byte)'t')
            {
                text = Encoding.UTF8.GetString(rawBytes, 4, rawBytes.Length - 4);
            }
            else
            {
                var container = LbpResourceContainer.TryParse(rawBytes);
                if (container == null || container.ResourceMagic != "SSP" || container.Method != (byte)'t')
                    return null;
                text = Encoding.UTF8.GetString(container.Data);
            }

            Vector3 damping = Vector3.Zero;
            Vector3 collideDamping = Vector3.Zero;
            Vector3 force = Vector3.Zero;
            Vector3 wind = Vector3.Zero;
            float windStrength = 0f;
            Vector3 windScale = Vector3.One;
            float windFrequency = 1f;
            float bboxMult = 1f;
            int springIterations = 10;
            bool sawAnyField = false;

            foreach (var rawLine in text.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;

                int sep = line.IndexOfAny(['\t', ' ']);
                if (sep <= 0) continue;

                string key = line[..sep].Trim();
                string val = line[(sep + 1)..].Trim();
                switch (key)
                {
                    case "Damping":
                        if (TryParseVec3(val, out var d)) { damping = d; sawAnyField = true; }
                        break;
                    case "CollideDamping":
                        if (TryParseVec3(val, out var cd)) { collideDamping = cd; sawAnyField = true; }
                        break;
                    case "Force":
                        if (TryParseVec3(val, out var f)) { force = f; sawAnyField = true; }
                        break;
                    case "Wind":
                        if (TryParseVec3(val, out var w)) { wind = w; sawAnyField = true; }
                        break;
                    case "WindStrength":
                        if (TryParseFloat(val, out float ws)) { windStrength = ws; sawAnyField = true; }
                        break;
                    case "WindScale":
                        if (TryParseVec3(val, out var wsc)) { windScale = wsc; sawAnyField = true; }
                        break;
                    case "WindFrequency":
                        if (TryParseFloat(val, out float wf)) { windFrequency = wf; sawAnyField = true; }
                        break;
                    case "BoundingBoxMultiplier":
                        if (TryParseFloat(val, out float bb)) { bboxMult = bb; sawAnyField = true; }
                        break;
                    case "SpringIterations":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int si)) { springIterations = si; sawAnyField = true; }
                        break;
                }
            }

            if (!sawAnyField)
                return null;

            return new LbpSoftPhysSettings(
                damping, collideDamping, force, wind, windStrength, windScale, windFrequency, bboxMult, springIterations);
        }

        private static bool TryParseFloat(string s, out float value) =>
            float.TryParse(s, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value) &&
            float.IsFinite(value);

        private static bool TryParseVec3(string s, out Vector3 value)
        {
            value = Vector3.Zero;
            var parts = s.Split(',');
            if (parts.Length < 3) return false;
            if (!TryParseFloat(parts[0].Trim(), out float x) ||
                !TryParseFloat(parts[1].Trim(), out float y) ||
                !TryParseFloat(parts[2].Trim(), out float z))
                return false;
            value = new Vector3(x, y, z);
            return true;
        }
    }
}
