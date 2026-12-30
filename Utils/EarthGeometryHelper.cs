using LbpArchiveToolkit.Models;
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace LbpArchiveToolkit.Utils
{
    public enum EarthProjectionMode
    {
        SphericalUInt16,
        SignedInt16,
        CraterRing
    }

    public readonly record struct ResolvedEarthBadge(
        EarthSlotItem Slot,
        Vector3D UnitNormal,
        Point3D SurfacePoint,
        Point3D BadgeCenter,
        Vector3D Right,
        Vector3D Up,
        double HalfWidth,
        double HalfHeight,
        bool UsedFallbackCrater);

    public sealed record SphereMeshData(
        Point3D[] Positions,
        Vector3D[] Normals,
        Point[] TextureCoordinates,
        int[] TriangleIndices);

    /// <summary>
    /// Pure 3D geometry helpers for the WPF Viewport3D Earth Viewer:
    /// spherical coordinate projections, LBP1/LBP3 crater slot positions (from cwlib's Crater enum),
    /// overlap separation, sphere/badge mesh builders, and orbit camera math.
    /// </summary>
    public static class EarthGeometryHelper
    {
        // Unit-sphere crater vectors sourced from cwlib's Crater.java (82 slots each).
        public static readonly Vector3D[] Lbp1Craters =
        [
            new(0.31077105, -0.83225715, -0.45909613),
            new(0.4628601, 0.86776716, 0.18094404),
            new(0.7486169, 0.60400087, 0.27341494),
            new(0.39563915, -0.8774683, -0.2711441),
            new(0.20288597, -0.9144148, -0.35026094),
            new(0.25761792, -0.9545006, -0.15020494),
            new(0.4088082, -0.9105484, -0.06146103),
            new(0.5479258, -0.82450265, -0.14132494),
            new(0.5672089, -0.7657998, -0.30302593),
            new(-0.172129, -0.322175, 0.9309),
            new(-0.05300901, -0.17990205, 0.9822552),
            new(-0.09783502, 0.025761006, 0.99486923),
            new(-0.4167152, -0.06320103, -0.9068374),
            new(-0.26614404, 0.79785514, -0.5409201),
            new(-0.07221399, 0.83258086, -0.5491759),
            new(0.8303515, 0.5512984, -0.08115804),
            new(0.6335288, 0.7239608, -0.27298695),
            new(0.754212, 0.614567, -0.231239),
            new(0.50869703, 0.8305341, -0.22680503),
            new(0.47776696, 0.87838393, -0.013427999),
            new(0.62219197, 0.75183296, 0.21822998),
            new(0.8079443, 0.5790812, 0.109046035),
            new(0.35630608, 0.3279511, 0.8749252),
            new(0.512454, 0.366131, 0.776749),
            new(0.98978335, -0.14198504, 0.013014005),
            new(0.99952567, -0.023080993, 0.020388993),
            new(0.9697515, -0.2230121, 0.09923604),
            new(0.98948795, 0.023391997, 0.14271098),
            new(0.965258, -0.047163, 0.257007),
            new(0.6841198, 0.72766775, -0.049796984),
            new(-0.55120695, -0.33277997, -0.7651329),
            new(0.3719329, 0.50006884, 0.7820467),
            new(-0.38784105, -0.21594504, -0.8960731),
            new(-0.4184162, -0.49700522, -0.76020634),
            new(-0.261681, -0.104449, -0.959486),
            new(-0.26347908, 0.8988393, 0.3502381),
            new(-0.05115603, 0.7022214, -0.7101184),
            new(-0.021189002, -0.70984006, 0.70404404),
            new(-0.7321999, 0.41059193, 0.54341286),
            new(0.8426612, -0.19560504, -0.50165814),
            new(-0.24126509, -0.2668241, -0.93305737),
            new(0.7592101, -0.010854001, 0.65075505),
            new(-0.9484006, -0.20853193, -0.2388529),
            new(-0.9016544, -0.39435717, -0.17748709),
            new(-0.8763887, -0.40167686, -0.26570392),
            new(-0.93659484, -0.32658395, -0.12701596),
            new(-0.92078555, -0.31372318, -0.23180114),
            new(-0.8799429, -0.34116998, -0.33061096),
            new(-0.91347873, -0.25022894, -0.3208459),
            new(-0.95822436, -0.24382709, -0.14951406),
            new(0.4321622, -0.37104517, -0.8219254),
            new(-0.23641692, 0.6839048, -0.69020385),
            new(-0.6752077, -0.6518117, -0.34530583),
            new(-0.8629373, 0.5012612, -0.06384702),
            new(-0.41883606, -0.85028714, 0.31872904),
            new(-0.027164994, 0.6557988, 0.7544468),
            new(-0.5452938, -0.13882895, -0.82666874),
            new(0.61655706, 0.18021101, -0.76640815),
            new(0.17522402, -0.8983221, 0.40288207),
            new(-0.32325393, -0.12421998, 0.9381238),
            new(0.95858824, -0.18041405, 0.22036205),
            new(0.84370273, 0.2576859, -0.47091785),
            new(0.86589384, 0.25325894, 0.4313789),
            new(0.24578999, 0.36295098, -0.8988069),
            new(0.46892294, -0.76497185, -0.44150794),
            new(-0.3769459, -0.3602679, -0.85329884),
            new(0.11805903, 0.3125141, -0.9425482),
            new(0.24369888, 0.2274599, -0.9428005),
            new(-0.20356704, -0.44608912, -0.8715302),
            new(-0.82691664, -0.26985687, 0.4933418),
            new(-0.76749134, -0.24230312, 0.5935033),
            new(-0.80561, -0.125551, 0.57899),
            new(-0.8650643, -0.15859807, 0.47593117),
            new(-0.5884999, -0.7519028, 0.29716995),
            new(-0.47690418, -0.8752783, 0.08031403),
            new(-0.60155725, -0.7851503, 0.14720006),
            new(-0.34879893, -0.9241368, 0.15591797),
            new(-0.8888866, 0.30699086, -0.34005484),
            new(-0.8180849, 0.51174086, -0.26240894),
            new(-0.94460547, 0.32007915, -0.07259504),
            new(-0.956602, 0.193788, -0.217621),
            new(0.5242757, -0.5701827, 0.6324766)
        ];

        public static readonly Vector3D[] Lbp3Craters =
        [
            new(0.22778413, -0.8169135, -0.5298743),
            new(0.4678959, 0.87881374, 0.09359398),
            new(0.777997, 0.610497, 0.148371),
            new(0.3390612, -0.8742445, -0.3474682),
            new(0.12523201, -0.9050611, -0.40642506),
            new(0.17382409, -0.95636547, -0.23484112),
            new(0.37352908, -0.91859126, -0.12909803),
            new(0.5248221, -0.8119892, -0.25541207),
            new(0.5248129, -0.74482983, -0.41206792),
            new(-0.041708987, -0.32910192, 0.9433728),
            new(0.11623898, -0.19960797, 0.9729569),
            new(0.053192973, 0.025618987, 0.99825555),
            new(-0.5848139, -0.03537499, -0.81039584),
            new(-0.29595807, 0.92773426, -0.22741605),
            new(-0.09560399, 0.9576028, -0.27176595),
            new(0.8138356, 0.53664476, -0.22289892),
            new(0.58721685, 0.7002269, -0.40602794),
            new(0.7134027, 0.60602474, -0.35183886),
            new(0.4924268, 0.8124397, -0.3121819),
            new(0.46152917, 0.8812123, -0.102253035),
            new(0.64410996, 0.7576859, 0.10504498),
            new(0.813017, 0.58145, -0.030317),
            new(0.4763743, 0.3434002, 0.8094095),
            new(0.62834, 0.34902, 0.695251),
            new(0.9767195, -0.14132607, -0.16138807),
            new(0.98970294, -0.018697998, -0.14190999),
            new(0.96940535, -0.2348231, -0.07149502),
            new(0.9994955, 0.025358012, -0.019124009),
            new(0.99357015, -0.06181501, 0.09485401),
            new(0.6593018, 0.73002976, -0.17993794),
            new(-0.69867504, -0.32301602, -0.63836807),
            new(0.51312673, 0.5000767, 0.69758457),
            new(-0.55164087, -0.21482195, -0.8059429),
            new(-0.56181186, -0.49182987, -0.6651848),
            new(-0.4477672, -0.08849304, -0.88976043),
            new(-0.20835088, 0.8911815, 0.4029708),
            new(-0.11301704, 0.8784243, -0.4643252),
            new(0.08895204, -0.7097124, 0.6988534),
            new(-0.9445418, -0.050015993, 0.32455993),
            new(0.74562633, -0.1843541, -0.6403553),
            new(-0.31536397, -0.19392496, -0.9289449),
            new(0.85473895, -0.010594999, 0.5189499),
            new(-0.9766321, -0.20016304, -0.078259006),
            new(-0.9172905, -0.39529023, -0.04820503),
            new(-0.91303694, -0.38422298, -0.13687998),
            new(-0.9418622, -0.33555508, 0.017276004),
            new(-0.9491289, -0.30334398, -0.08447899),
            new(-0.92981476, -0.31520292, -0.18997796),
            new(-0.95851827, -0.23114106, -0.16678305),
            new(-0.9693676, -0.2455579, 0.005259998),
            new(0.28622508, -0.36067012, -0.8876893),
            new(-0.316601, 0.852023, -0.416918),
            new(-0.7317929, -0.6429439, -0.22605798),
            new(-0.8620861, 0.50048107, 0.07953801),
            new(-0.35759908, -0.8473742, 0.39253008),
            new(0.09271405, 0.6559274, 0.74910843),
            new(-0.690833, -0.132761, -0.710721),
            new(0.48501617, 0.19240208, -0.8530773),
            new(0.23542188, -0.9010166, 0.3643428),
            new(-0.18722709, -0.12533206, 0.97428846),
            new(0.97940934, -0.19448908, 0.05414302),
            new(0.7533981, 0.26474202, -0.6019161),
            new(0.9250968, 0.25169894, 0.28432995),
            new(-0.54199266, 0.41537574, -0.7305525),
            new(0.39728823, -0.7529645, -0.5246013),
            new(-0.48730212, -0.3744961, -0.78885317),
            new(-0.4388629, 0.5225128, -0.73101276),
            new(-0.5598222, 0.5301392, -0.63682926),
            new(-0.3145371, -0.38218415, -0.8689083),
            new(-0.75691617, -0.24991706, 0.60383713),
            new(-0.6758379, -0.25107795, 0.6929669),
            new(-0.6971328, -0.13262197, 0.7045688),
            new(-0.7775172, -0.13172904, 0.6149101),
            new(-0.5378789, -0.74035084, 0.40319592),
            new(-0.4347799, -0.88440377, 0.16969496),
            new(-0.5762558, -0.7797927, 0.2446479),
            new(-0.2941059, -0.9257966, 0.23749189),
            new(-0.9226437, 0.3269559, -0.20451994),
            new(-0.844277, 0.521593, -0.123033),
            new(-0.94591147, 0.31479314, 0.078466035),
            new(-0.97560966, 0.20564793, -0.076776974),
            new(0.83252716, -0.5501321, 0.06521601)
        ];

        public static Vector3D LocationToUnitVector(
            ushort x,
            ushort y,
            EarthProjectionMode mode,
            int slotIndex,
            int gameVersion,
            bool hasLocation,
            out bool usedFallbackCrater)
        {
            usedFallbackCrater = false;

            if (mode == EarthProjectionMode.CraterRing || !hasLocation || (x == 0 && y == 34000))
            {
                usedFallbackCrater = mode != EarthProjectionMode.CraterRing;
                return GetCraterNormal(slotIndex, gameVersion);
            }

            if (mode == EarthProjectionMode.SignedInt16)
            {
                short sx = unchecked((short)x);
                short sy = unchecked((short)y);
                double lon = (sx / 32768.0) * Math.PI;
                double lat = (sy / 32767.0) * (Math.PI * 0.5);
                return SphericalToUnitVector(lon, lat);
            }

            // Default: SphericalUInt16 from dry.db where locationX spans [0..65535] (longitude)
            // and locationY spans [0..32767] (colatitude: 0=north pole, 16384=equator, 32767=south pole).
            // Offset longitude by +pi so lon=0 aligns with -Z on LBP's earth2 mesh (matching
            // decoration/sticker placement on sample planets).
            double uLon = (x / 65536.0) * (Math.PI * 2.0) + Math.PI;
            double clampedY = Math.Min(y, (ushort)32767);
            double uLat = (0.5 - (clampedY / 32767.0)) * Math.PI;
            return SphericalToUnitVector(uLon, uLat);
        }

        public static Vector3D SphericalToUnitVector(double lonRad, double latRad)
        {
            double cosLat = Math.Cos(latRad);
            var v = new Vector3D(
                cosLat * Math.Sin(lonRad),
                Math.Sin(latRad),
                cosLat * Math.Cos(lonRad));
            v.Normalize();
            return v;
        }

        public static Vector3D GetCraterNormal(int slotIndex, int gameVersion)
        {
            var table = gameVersion == 3 ? Lbp3Craters : Lbp1Craters;
            int safeIndex = ((slotIndex % table.Length) + table.Length) % table.Length;
            var n = table[safeIndex];
            n.Normalize();
            return n;
        }

        public static List<ResolvedEarthBadge> ResolveSlotPositions(
            IReadOnlyList<EarthSlotItem> slots,
            EarthProjectionMode mode,
            double globeRadius,
            Func<Vector3D, double>? surfaceRadiusSampler = null,
            bool showPins = true,
            Vector3D? avoidNormal = null,
            double avoidAngularRadius = 0.0)
        {
            var results = new List<ResolvedEarthBadge>(slots.Count);
            if (slots.Count == 0) return results;

            double safeGlobeRadius = Math.Max(0.2, globeRadius);
            var normals = new Vector3D[slots.Count];
            var angularRadii = new double[slots.Count];
            var scales = new double[slots.Count];
            var elevations = new double[slots.Count];
            var halfSizes = new double[slots.Count];
            var usedFallbacks = new bool[slots.Count];
            var spiralSteps = new int[slots.Count];

            const double goldenAngle = 2.399963229728653;
            const double badgeRingFactor = 1.16; // accounts for border ring outside the badge icon
            const double pairPadding = 0.025;    // small visible breathing room between badges

            Vector3D? unitAvoid = null;
            if (avoidNormal.HasValue && avoidNormal.Value.LengthSquared > 1e-8 && avoidAngularRadius > 0.0)
            {
                var n = avoidNormal.Value;
                n.Normalize();
                unitAvoid = n;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                var slot = slots[i];
                double scale = slot.IsAdventurePlanet ? 1.28 : (slot.Level.IsSubLevel ? 0.85 : 1.0);
                // Matched to RSX orbit sphere (3398 / 3276.7 = 1.037 * R_earth => +0.061 above 1.65)
                // and foreshortened on-screen badge ratio from real-game ima_taka & yu-kamone shots
                // (at D=4.73, front badges enlarge by 4.43/3.02 = 1.47x, so halfW=0.165 puts the
                // icon disc at ~14.7% and 3D backing ring at ~18.8% of globe diameter).
                double elevation = showPins
                    ? (slot.IsAdventurePlanet ? 0.082 : (slot.Level.IsSubLevel ? 0.048 : 0.061))
                    : (slot.IsAdventurePlanet ? 0.056 : (slot.Level.IsSubLevel ? 0.035 : 0.045));
                double halfW = 0.165 * scale;
                double angRadius = (halfW * badgeRingFactor) / safeGlobeRadius;

                scales[i] = scale;
                elevations[i] = elevation;
                halfSizes[i] = halfW;
                angularRadii[i] = angRadius;

                var baseNormal = LocationToUnitVector(
                    slot.LocationX,
                    slot.LocationY,
                    mode,
                    i,
                    slot.GameVersion,
                    slot.HasLocation,
                    out bool usedFallback);
                usedFallbacks[i] = usedFallback;

                // Spread overlapping or tightly clustered coordinates on the local tangent plane
                // using a golden-angle spiral until clear of every previously placed badge and the polaroid.
                var adjusted = baseNormal;
                int spiralStep = 0;
                if (HasAngularOverlap(adjusted, angRadius, normals, angularRadii, i, pairPadding, unitAvoid, avoidAngularRadius))
                {
                    ComputeTangentBasis(baseNormal, out var baseRight, out var baseUp);
                    for (spiralStep = 1; spiralStep <= 250; spiralStep++)
                    {
                        double radius = (angRadius * 1.45) * Math.Sqrt(spiralStep);
                        double angle = spiralStep * goldenAngle;
                        var candidate = baseNormal + baseRight * (Math.Cos(angle) * radius) + baseUp * (Math.Sin(angle) * radius);
                        candidate.Normalize();
                        adjusted = candidate;
                        if (!HasAngularOverlap(adjusted, angRadius, normals, angularRadii, i, pairPadding, unitAvoid, avoidAngularRadius))
                            break;
                    }
                }

                normals[i] = adjusted;
                spiralSteps[i] = spiralStep;
            }

            // Gentle iterative pairwise repulsion relaxation on the sphere (matching LBP's badge pushing)
            // to guarantee no residual overlap between badges or with the creator's Polaroid.
            const int relaxIterations = 12;
            for (int iter = 0; iter < relaxIterations; iter++)
            {
                bool moved = false;

                if (unitAvoid is { } pNorm)
                {
                    for (int i = 0; i < slots.Count; i++)
                    {
                        double minAng = avoidAngularRadius + angularRadii[i] + pairPadding;
                        double dot = Math.Clamp(Vector3D.DotProduct(normals[i], pNorm), -1.0, 1.0);
                        double ang = Math.Acos(dot);
                        if (ang < minAng)
                        {
                            var push = normals[i] - pNorm * dot;
                            if (push.LengthSquared < 1e-10)
                            {
                                ComputeTangentBasis(pNorm, out push, out _);
                            }
                            else
                            {
                                push.Normalize();
                            }
                            var next = normals[i] + push * (minAng - ang);
                            next.Normalize();
                            normals[i] = next;
                            moved = true;
                        }
                    }
                }

                for (int i = 0; i < slots.Count; i++)
                {
                    for (int j = i + 1; j < slots.Count; j++)
                    {
                        double minAng = angularRadii[i] + angularRadii[j] + pairPadding;
                        double dot = Math.Clamp(Vector3D.DotProduct(normals[i], normals[j]), -1.0, 1.0);
                        double ang = Math.Acos(dot);
                        if (ang < minAng)
                        {
                            var delta = normals[i] - normals[j];
                            if (delta.LengthSquared < 1e-10)
                            {
                                ComputeTangentBasis(normals[i], out delta, out _);
                            }
                            else
                            {
                                delta.Normalize();
                            }
                            double halfPush = (minAng - ang) * 0.52;
                            var ni = normals[i] + delta * halfPush;
                            var nj = normals[j] - delta * halfPush;
                            ni.Normalize();
                            nj.Normalize();
                            normals[i] = ni;
                            normals[j] = nj;
                            moved = true;
                        }
                    }
                }

                if (!moved) break;
            }

            for (int i = 0; i < slots.Count; i++)
            {
                var adjusted = normals[i];
                ComputeTangentBasis(adjusted, out var right, out var up);

                double localRadius = surfaceRadiusSampler != null
                    ? surfaceRadiusSampler(adjusted)
                    : globeRadius;

                var surfacePoint = new Point3D(
                    adjusted.X * localRadius,
                    adjusted.Y * localRadius,
                    adjusted.Z * localRadius);

                double badgeRadius = localRadius + elevations[i] + ((spiralSteps[i] % 4) * 0.008);
                var badgeCenter = new Point3D(
                    adjusted.X * badgeRadius,
                    adjusted.Y * badgeRadius,
                    adjusted.Z * badgeRadius);

                results.Add(new ResolvedEarthBadge(
                    slots[i],
                    adjusted,
                    surfacePoint,
                    badgeCenter,
                    right,
                    up,
                    halfSizes[i],
                    halfSizes[i],
                    usedFallbacks[i]));
            }

            return results;
        }

        private static bool HasAngularOverlap(
            Vector3D candidate,
            double candidateRadius,
            Vector3D[] placed,
            double[] placedRadii,
            int count,
            double padding,
            Vector3D? avoidNormal,
            double avoidAngularRadius)
        {
            if (avoidNormal is { } pNorm)
            {
                double minDot = Math.Cos(Math.Min(Math.PI, avoidAngularRadius + candidateRadius + padding));
                if (Vector3D.DotProduct(candidate, pNorm) > minDot)
                    return true;
            }

            for (int j = 0; j < count; j++)
            {
                double minDot = Math.Cos(Math.Min(Math.PI, candidateRadius + placedRadii[j] + padding));
                if (Vector3D.DotProduct(candidate, placed[j]) > minDot)
                    return true;
            }
            return false;
        }

        public static void ComputeTangentBasis(Vector3D unitNormal, out Vector3D right, out Vector3D up)
        {
            var worldUp = Math.Abs(unitNormal.Y) > 0.92
                ? new Vector3D(0, 0, -1)
                : new Vector3D(0, 1, 0);

            right = Vector3D.CrossProduct(worldUp, unitNormal);
            if (right.LengthSquared < 1e-10)
            {
                right = new Vector3D(1, 0, 0);
            }
            else
            {
                right.Normalize();
            }

            up = Vector3D.CrossProduct(unitNormal, right);
            up.Normalize();
        }

        public static SphereMeshData BuildSphereMeshData(double radius, int lonSegments = 64, int latSegments = 32)
        {
            int cols = lonSegments + 1;
            int rows = latSegments + 1;
            int vertCount = cols * rows;

            var positions = new Point3D[vertCount];
            var normals = new Vector3D[vertCount];
            var texCoords = new Point[vertCount];
            var indices = new int[lonSegments * latSegments * 6];

            int v = 0;
            for (int y = 0; y <= latSegments; y++)
            {
                double vCoord = (double)y / latSegments;
                double lat = (0.5 - vCoord) * Math.PI; // +pi/2 at north pole (v=0), -pi/2 at south pole (v=1)
                double cosLat = Math.Cos(lat);
                double sinLat = Math.Sin(lat);

                for (int x = 0; x <= lonSegments; x++)
                {
                    double uCoord = (double)x / lonSegments;
                    double lon = uCoord * Math.PI * 2.0;
                    double nx = cosLat * Math.Sin(lon);
                    double ny = sinLat;
                    double nz = cosLat * Math.Cos(lon);

                    normals[v] = new Vector3D(nx, ny, nz);
                    positions[v] = new Point3D(nx * radius, ny * radius, nz * radius);
                    texCoords[v] = new Point(uCoord, vCoord);
                    v++;
                }
            }

            int idx = 0;
            for (int y = 0; y < latSegments; y++)
            {
                for (int x = 0; x < lonSegments; x++)
                {
                    int i0 = y * cols + x;
                    int i1 = i0 + 1;
                    int i2 = i0 + cols;
                    int i3 = i2 + 1;

                    // Counter-clockwise outward winding for WPF Viewport3D.
                    indices[idx++] = i0;
                    indices[idx++] = i2;
                    indices[idx++] = i1;

                    indices[idx++] = i1;
                    indices[idx++] = i2;
                    indices[idx++] = i3;
                }
            }

            return new SphereMeshData(positions, normals, texCoords, indices);
        }

        public static MeshGeometry3D BuildOrientedDisc(
            Point3D center,
            Vector3D normal,
            Vector3D right,
            Vector3D up,
            double radius,
            int segments = 32)
        {
            var mesh = new MeshGeometry3D();

            mesh.Positions.Add(center);
            mesh.Normals.Add(normal);
            mesh.TextureCoordinates.Add(new Point(0.5, 0.5));

            double step = (Math.PI * 2.0) / segments;
            for (int i = 0; i < segments; i++)
            {
                double angle = i * step;
                double cx = Math.Cos(angle);
                double sy = Math.Sin(angle);

                mesh.Positions.Add(center + right * (cx * radius) + up * (sy * radius));
                mesh.Normals.Add(normal);
                // Map [-1, 1] -> [0, 1] with +up mapped to v=0 (top of image).
                mesh.TextureCoordinates.Add(new Point(0.5 + 0.5 * cx, 0.5 - 0.5 * sy));
            }

            // Counter-clockwise outward winding matching right x up == normal.
            for (int i = 0; i < segments; i++)
            {
                int i1 = 1 + i;
                int i2 = 1 + ((i + 1) % segments);
                mesh.TriangleIndices.Add(0);
                mesh.TriangleIndices.Add(i1);
                mesh.TriangleIndices.Add(i2);
            }

            mesh.Freeze();
            return mesh;
        }

        public static MeshGeometry3D BuildOrientedScallopedDisc(
            Point3D center,
            Vector3D normal,
            Vector3D right,
            Vector3D up,
            double baseRadius,
            double bumpAmplitude,
            int lobes = 12)
        {
            int segments = lobes * 4;
            var mesh = new MeshGeometry3D();

            mesh.Positions.Add(center);
            mesh.Normals.Add(normal);
            mesh.TextureCoordinates.Add(new Point(0.5, 0.5));

            double step = (Math.PI * 2.0) / segments;
            for (int i = 0; i < segments; i++)
            {
                double angle = i * step;
                double r = baseRadius + bumpAmplitude * (0.5 + 0.5 * Math.Cos(angle * lobes));
                double cx = Math.Cos(angle);
                double sy = Math.Sin(angle);

                mesh.Positions.Add(center + right * (cx * r) + up * (sy * r));
                mesh.Normals.Add(normal);
                mesh.TextureCoordinates.Add(new Point(0.5 + 0.5 * cx, 0.5 - 0.5 * sy));
            }

            for (int i = 0; i < segments; i++)
            {
                int i1 = 1 + i;
                int i2 = 1 + ((i + 1) % segments);
                mesh.TriangleIndices.Add(0);
                mesh.TriangleIndices.Add(i1);
                mesh.TriangleIndices.Add(i2);
            }

            mesh.Freeze();
            return mesh;
        }

        /// <summary>
        /// Builds a 3D accordion-pleated Team Picked rosette with two overlapping swallowtail ribbon tails
        /// and a beveled inner rim mesh. Uses flat per-facet normals so lighting produces crisp folded creases.
        /// </summary>
        public static (MeshGeometry3D RibbonMesh, MeshGeometry3D InnerRimMesh) BuildPleatedRosette(
            Point3D badgeCenter,
            Vector3D normal,
            Vector3D right,
            Vector3D up,
            double badgeRadius,
            int pleats = 26)
        {
            pleats = Math.Max(12, pleats);
            var n = normal;
            if (n.LengthSquared > 1e-12) n.Normalize();

            var ribbon = new MeshGeometry3D();
            var rim = new MeshGeometry3D();

            void AddFlatQuad(MeshGeometry3D target, Point3D p0, Point3D p1, Point3D p2, Point3D p3)
            {
                var fn = Vector3D.CrossProduct(p1 - p0, p2 - p0);
                if (fn.LengthSquared < 1e-14)
                    fn = n;
                else
                    fn.Normalize();

                int b = target.Positions.Count;
                target.Positions.Add(p0);
                target.Positions.Add(p1);
                target.Positions.Add(p2);
                target.Positions.Add(p3);
                target.Normals.Add(fn);
                target.Normals.Add(fn);
                target.Normals.Add(fn);
                target.Normals.Add(fn);
                target.TextureCoordinates.Add(new Point(0, 0));
                target.TextureCoordinates.Add(new Point(1, 0));
                target.TextureCoordinates.Add(new Point(1, 1));
                target.TextureCoordinates.Add(new Point(0, 1));
                target.TriangleIndices.Add(b);
                target.TriangleIndices.Add(b + 1);
                target.TriangleIndices.Add(b + 2);
                target.TriangleIndices.Add(b);
                target.TriangleIndices.Add(b + 2);
                target.TriangleIndices.Add(b + 3);
            }

            void AddFlatTri(MeshGeometry3D target, Point3D p0, Point3D p1, Point3D p2)
            {
                var fn = Vector3D.CrossProduct(p1 - p0, p2 - p0);
                if (fn.LengthSquared < 1e-14)
                    fn = n;
                else
                    fn.Normalize();

                int b = target.Positions.Count;
                target.Positions.Add(p0);
                target.Positions.Add(p1);
                target.Positions.Add(p2);
                target.Normals.Add(fn);
                target.Normals.Add(fn);
                target.Normals.Add(fn);
                target.TextureCoordinates.Add(new Point(0, 0));
                target.TextureCoordinates.Add(new Point(1, 0));
                target.TextureCoordinates.Add(new Point(0.5, 1));
                target.TriangleIndices.Add(b);
                target.TriangleIndices.Add(b + 1);
                target.TriangleIndices.Add(b + 2);
            }

            Point3D Pt(double x, double y, double z) =>
                badgeCenter + right * x + up * y + n * z;

            double foldDepth = badgeRadius * 0.085;
            double collarZ = -badgeRadius * 0.130;

            double innerPeakR = badgeRadius * 1.05;
            double innerValleyR = badgeRadius * 1.03;
            double outerPeakR = badgeRadius * 1.50;
            double outerValleyR = badgeRadius * 1.38;

            double zInnerPeak = collarZ + foldDepth * 0.35;
            double zInnerValley = collarZ - foldDepth * 0.25;
            double zOuterPeak = collarZ + foldDepth * 0.90;
            double zOuterValley = collarZ - foldDepth * 0.90;
            double zBack = collarZ - foldDepth * 1.15;

            int steps = pleats * 2;
            double stepAngle = (Math.PI * 2.0) / steps;

            // 1. 3D accordion-pleated collar + outer thickness skirt.
            for (int i = 0; i < steps; i++)
            {
                int iNext = (i + 1) % steps;
                bool isPeak0 = (i % 2) == 0;
                bool isPeak1 = (iNext % 2) == 0;

                double a0 = i * stepAngle;
                double a1 = iNext * stepAngle;
                double c0 = Math.Cos(a0), s0 = Math.Sin(a0);
                double c1 = Math.Cos(a1), s1 = Math.Sin(a1);

                double rIn0 = isPeak0 ? innerPeakR : innerValleyR;
                double rOut0 = isPeak0 ? outerPeakR : outerValleyR;
                double zIn0 = isPeak0 ? zInnerPeak : zInnerValley;
                double zOut0 = isPeak0 ? zOuterPeak : zOuterValley;

                double rIn1 = isPeak1 ? innerPeakR : innerValleyR;
                double rOut1 = isPeak1 ? outerPeakR : outerValleyR;
                double zIn1 = isPeak1 ? zInnerPeak : zInnerValley;
                double zOut1 = isPeak1 ? zOuterPeak : zOuterValley;

                var inP0 = Pt(c0 * rIn0, s0 * rIn0, zIn0);
                var outP0 = Pt(c0 * rOut0, s0 * rOut0, zOut0);
                var outP1 = Pt(c1 * rOut1, s1 * rOut1, zOut1);
                var inP1 = Pt(c1 * rIn1, s1 * rIn1, zIn1);

                // Winding: radial (in -> out) x tangent (a0 -> a1) = +normal
                AddFlatQuad(ribbon, inP0, outP0, outP1, inP1);

                // Outer zigzag edge skirt so oblique angles look solid instead of paper-thin.
                var backOut0 = Pt(c0 * rOut0, s0 * rOut0, zBack);
                var backOut1 = Pt(c1 * rOut1, s1 * rOut1, zBack);
                AddFlatQuad(ribbon, outP0, backOut0, backOut1, outP1);
            }

            // 2. Two overlapping V-notched swallowtail ribbon tails tucked behind the bottom of the pleats.
            void AddTail(double anchorX, double anchorY, double angleRad, double length, double topHalfW, double botHalfW, double notchDepth, double zStart, double zEnd, double creaseZ)
            {
                // Direction pointing down along the tail, rotated by angleRad from -up (+angle leans right).
                double dirX = Math.Sin(angleRad);
                double dirY = -Math.Cos(angleRad);
                // Perpendicular pointing right across the tail width.
                double perpX = Math.Cos(angleRad);
                double perpY = Math.Sin(angleRad);

                Point3D TailPt(double across, double along, double zOff) =>
                    Pt(anchorX + perpX * across + dirX * along,
                       anchorY + perpY * across + dirY * along,
                       zOff);

                var topL = TailPt(-topHalfW, 0.0, zStart);
                var topC = TailPt(0.0, 0.0, zStart + creaseZ);
                var topR = TailPt(topHalfW, 0.0, zStart);

                double notchAlong = length - notchDepth;
                double notchT = notchAlong / Math.Max(1e-6, length);
                double zNotch = zStart + (zEnd - zStart) * notchT;

                var midC = TailPt(0.0, notchAlong, zNotch + creaseZ);
                var botL = TailPt(-botHalfW, length, zEnd);
                var botR = TailPt(botHalfW, length, zEnd);

                // Left half (outer edge to central crease) — CCW outward normal points toward +n.
                AddFlatTri(ribbon, topL, botL, midC);
                AddFlatTri(ribbon, topL, midC, topC);
                // Right half (central crease to outer edge).
                AddFlatTri(ribbon, topC, midC, botR);
                AddFlatTri(ribbon, topC, botR, topR);
            }

            // Back-left tail (slightly longer, leans gently left)
            AddTail(
                anchorX: -badgeRadius * 0.07,
                anchorY: -badgeRadius * 0.80,
                angleRad: -0.15,
                length: badgeRadius * 1.48,
                topHalfW: badgeRadius * 0.25,
                botHalfW: badgeRadius * 0.30,
                notchDepth: badgeRadius * 0.48,
                zStart: collarZ - foldDepth * 1.45,
                zEnd: collarZ - foldDepth * 1.85,
                creaseZ: badgeRadius * 0.028);

            // Front-right tail (slightly shorter, overlaps across the front of the left tail)
            AddTail(
                anchorX: badgeRadius * 0.08,
                anchorY: -badgeRadius * 0.78,
                angleRad: 0.19,
                length: badgeRadius * 1.32,
                topHalfW: badgeRadius * 0.24,
                botHalfW: badgeRadius * 0.29,
                notchDepth: badgeRadius * 0.44,
                zStart: collarZ - foldDepth * 1.20,
                zEnd: collarZ - foldDepth * 1.55,
                creaseZ: badgeRadius * 0.028);

            // 3. Thin glowing beveled inner rim hugging the badge face right inside the pleats.
            int rimSegs = Math.Max(32, pleats * 2);
            double rimStep = (Math.PI * 2.0) / rimSegs;
            double rimInR = badgeRadius * 1.00;
            double rimOutR = badgeRadius * 1.10;
            double rimZIn = -badgeRadius * 0.025;
            double rimZOut = -badgeRadius * 0.070;

            for (int i = 0; i < rimSegs; i++)
            {
                int iNext = (i + 1) % rimSegs;
                double a0 = i * rimStep;
                double a1 = iNext * rimStep;
                double c0 = Math.Cos(a0), s0 = Math.Sin(a0);
                double c1 = Math.Cos(a1), s1 = Math.Sin(a1);

                var rIn0 = Pt(c0 * rimInR, s0 * rimInR, rimZIn);
                var rOut0 = Pt(c0 * rimOutR, s0 * rimOutR, rimZOut);
                var rOut1 = Pt(c1 * rimOutR, s1 * rimOutR, rimZOut);
                var rIn1 = Pt(c1 * rimInR, s1 * rimInR, rimZIn);
                AddFlatQuad(rim, rIn0, rOut0, rOut1, rIn1);
            }

            ribbon.Freeze();
            rim.Freeze();
            return (ribbon, rim);
        }

        public static MeshGeometry3D BuildOrientedQuad(
            Point3D center,
            Vector3D normal,
            Vector3D right,
            Vector3D up,
            double halfWidth,
            double halfHeight)
        {
            var mesh = new MeshGeometry3D();

            var bl = center - right * halfWidth - up * halfHeight;
            var br = center + right * halfWidth - up * halfHeight;
            var tr = center + right * halfWidth + up * halfHeight;
            var tl = center - right * halfWidth + up * halfHeight;

            mesh.Positions.Add(bl);
            mesh.Positions.Add(br);
            mesh.Positions.Add(tr);
            mesh.Positions.Add(tl);

            mesh.Normals.Add(normal);
            mesh.Normals.Add(normal);
            mesh.Normals.Add(normal);
            mesh.Normals.Add(normal);

            mesh.TextureCoordinates.Add(new Point(0, 1));
            mesh.TextureCoordinates.Add(new Point(1, 1));
            mesh.TextureCoordinates.Add(new Point(1, 0));
            mesh.TextureCoordinates.Add(new Point(0, 0));

            mesh.TriangleIndices.Add(0);
            mesh.TriangleIndices.Add(1);
            mesh.TriangleIndices.Add(2);
            mesh.TriangleIndices.Add(0);
            mesh.TriangleIndices.Add(2);
            mesh.TriangleIndices.Add(3);

            mesh.Freeze();
            return mesh;
        }

        public static MeshGeometry3D BuildPinStalk(
            Point3D surfacePoint,
            Point3D topPoint,
            Vector3D right,
            Vector3D up,
            double halfThickness = 0.014)
        {
            var mesh = new MeshGeometry3D();

            // Simple 4-sided tapered prism connecting the globe surface to the badge frame.
            var b0 = surfacePoint - right * halfThickness - up * halfThickness;
            var b1 = surfacePoint + right * halfThickness - up * halfThickness;
            var b2 = surfacePoint + right * halfThickness + up * halfThickness;
            var b3 = surfacePoint - right * halfThickness + up * halfThickness;

            double topT = halfThickness * 0.65;
            var t0 = topPoint - right * topT - up * topT;
            var t1 = topPoint + right * topT - up * topT;
            var t2 = topPoint + right * topT + up * topT;
            var t3 = topPoint - right * topT + up * topT;

            mesh.Positions.Add(b0); mesh.Positions.Add(b1); mesh.Positions.Add(b2); mesh.Positions.Add(b3);
            mesh.Positions.Add(t0); mesh.Positions.Add(t1); mesh.Positions.Add(t2); mesh.Positions.Add(t3);

            // Side 0
            mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(5);
            mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(5); mesh.TriangleIndices.Add(4);
            // Side 1
            mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(6);
            mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(6); mesh.TriangleIndices.Add(5);
            // Side 2
            mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(3); mesh.TriangleIndices.Add(7);
            mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(7); mesh.TriangleIndices.Add(6);
            // Side 3
            mesh.TriangleIndices.Add(3); mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(4);
            mesh.TriangleIndices.Add(3); mesh.TriangleIndices.Add(4); mesh.TriangleIndices.Add(7);

            mesh.Freeze();
            return mesh;
        }

        public static (int X, int Y, int Size) ComputeCenteredSquareCrop(int width, int height)
        {
            if (width <= 0 || height <= 0) return (0, 0, 0);
            int size = Math.Min(width, height);
            return ((width - size) / 2, (height - size) / 2, size);
        }

        public static MeshGeometry3D BuildOrientedSlab(
            Point3D center,
            Vector3D normal,
            Vector3D right,
            Vector3D up,
            double halfWidth,
            double halfHeight,
            double halfThickness)
        {
            var mesh = new MeshGeometry3D();

            void AddQuad(Point3D p0, Point3D p1, Point3D p2, Point3D p3, Vector3D faceNormal)
            {
                int b = mesh.Positions.Count;
                mesh.Positions.Add(p0);
                mesh.Positions.Add(p1);
                mesh.Positions.Add(p2);
                mesh.Positions.Add(p3);
                mesh.Normals.Add(faceNormal);
                mesh.Normals.Add(faceNormal);
                mesh.Normals.Add(faceNormal);
                mesh.Normals.Add(faceNormal);
                mesh.TextureCoordinates.Add(new Point(0, 1));
                mesh.TextureCoordinates.Add(new Point(1, 1));
                mesh.TextureCoordinates.Add(new Point(1, 0));
                mesh.TextureCoordinates.Add(new Point(0, 0));
                mesh.TriangleIndices.Add(b);
                mesh.TriangleIndices.Add(b + 1);
                mesh.TriangleIndices.Add(b + 2);
                mesh.TriangleIndices.Add(b);
                mesh.TriangleIndices.Add(b + 2);
                mesh.TriangleIndices.Add(b + 3);
            }

            var fbl = center - right * halfWidth - up * halfHeight + normal * halfThickness;
            var fbr = center + right * halfWidth - up * halfHeight + normal * halfThickness;
            var ftr = center + right * halfWidth + up * halfHeight + normal * halfThickness;
            var ftl = center - right * halfWidth + up * halfHeight + normal * halfThickness;

            var bbl = center - right * halfWidth - up * halfHeight - normal * halfThickness;
            var bbr = center + right * halfWidth - up * halfHeight - normal * halfThickness;
            var btr = center + right * halfWidth + up * halfHeight - normal * halfThickness;
            var btl = center - right * halfWidth + up * halfHeight - normal * halfThickness;

            AddQuad(fbl, fbr, ftr, ftl, normal);    // Front
            AddQuad(bbr, bbl, btl, btr, -normal);   // Back
            AddQuad(ftl, ftr, btr, btl, up);        // Top
            AddQuad(bbl, bbr, fbr, fbl, -up);       // Bottom
            AddQuad(fbr, bbr, btr, ftr, right);     // Right
            AddQuad(bbl, fbl, ftl, btl, -right);    // Left

            mesh.Freeze();
            return mesh;
        }

        public static double ClampPitch(double pitchRad)
        {
            const double maxPitch = 1.4835298641951802; // 85 degrees
            return Math.Clamp(pitchRad, -maxPitch, maxPitch);
        }

        public static (Point3D Position, Vector3D LookDirection, Vector3D UpDirection) BuildOrbitCamera(
            double yawRad,
            double pitchRad,
            double distance)
        {
            double clampedPitch = ClampPitch(pitchRad);
            double cosPitch = Math.Cos(clampedPitch);
            var pos = new Point3D(
                distance * cosPitch * Math.Sin(yawRad),
                distance * Math.Sin(clampedPitch),
                distance * cosPitch * Math.Cos(yawRad));
            var look = new Vector3D(-pos.X, -pos.Y, -pos.Z);
            return (pos, look, new Vector3D(0, 1, 0));
        }

        public static (double YawRad, double PitchRad) VectorToYawPitch(Vector3D unitNormal)
        {
            var n = unitNormal;
            if (n.LengthSquared > 1e-12) n.Normalize();
            double yaw = Math.Atan2(n.X, n.Z);
            double pitch = ClampPitch(Math.Asin(Math.Clamp(n.Y, -1.0, 1.0)));
            return (yaw, pitch);
        }

        public static double ShortestAngleDelta(double fromRad, double toRad)
        {
            double diff = (toRad - fromRad) % (Math.PI * 2.0);
            if (diff > Math.PI) diff -= Math.PI * 2.0;
            if (diff < -Math.PI) diff += Math.PI * 2.0;
            return diff;
        }
    }
}
