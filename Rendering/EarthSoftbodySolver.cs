using LbpArchiveToolkit.Utils;
using System;
using System.Numerics;

namespace LbpArchiveToolkit.Rendering
{
    /// <summary>
    /// Lightweight damped rigid-pendulum solver for LittleBigPlanet softbody hanging decorations
    /// (e.g. garage_furry_dice.mol, tassels, cords, ornaments). Uses the mesh's pinned vertices
    /// (mass == 0) as the swing pivot, preserves 100% rigid cluster shape across UV-split seams
    /// (eliminating crumpling/tearing), and swings smoothly under world-space gravity (-Y) plus
    /// a gentle ambient breeze.
    /// </summary>
    internal sealed class EarthSoftbodySolver
    {
        private readonly Vector3[] _rest;
        private readonly Vector3[] _pos;
        private readonly float[] _bendWeight;
        private readonly Vector3 _pivot;
        private readonly Vector3 _axis;
        private readonly float _phaseSeed;

        // 2-axis pendulum angles & angular velocities (radians, in local orthogonal frame around _axis)
        private readonly Vector3 _tangentA;
        private readonly Vector3 _tangentB;
        private float _angleA;
        private float _angleB;
        private float _velA;
        private float _velB;
        private double _lastTime = double.NaN;
        private bool _hasLocalGrav;
        private Vector3 _localGrav;
        private Quaternion _currentRot = Quaternion.Identity;

        public Vector3[] Positions => _pos;
        public float[] BendWeights => _bendWeight;
        public Quaternion Rotation => _currentRot;

        public EarthSoftbodySolver(LbpSoftbodyData data, float phaseSeed = 0f)
        {
            int n = data.RestPositions.Length;
            _rest = new Vector3[n];
            _pos = new Vector3[n];
            _bendWeight = new float[n];
            _phaseSeed = phaseSeed;

            var pivotSum = Vector3.Zero;
            int pinnedCount = 0;
            var freeSum = Vector3.Zero;
            int freeCount = 0;

            for (int i = 0; i < n; i++)
            {
                var p = data.RestPositions[i];
                var v = new Vector3((float)p.X, (float)p.Y, (float)p.Z);
                _rest[i] = v;
                _pos[i] = v;

                if (data.Mass[i] <= 0.00001f)
                {
                    pivotSum += v;
                    pinnedCount++;
                }
                else
                {
                    freeSum += v;
                    freeCount++;
                }
            }

            _pivot = pinnedCount > 0 ? pivotSum / pinnedCount : Vector3.Zero;
            var freeCom = freeCount > 0 ? freeSum / freeCount : new Vector3(0f, -1f, 0f);
            var arm = freeCom - _pivot;
            float armLen = arm.Length();
            _axis = armLen > 1e-4f ? arm / armLen : new Vector3(0f, 0f, -1f);

            // Build orthonormal swing axes perpendicular to _axis.
            var helper = MathF.Abs(_axis.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            _tangentA = Vector3.Normalize(Vector3.Cross(_axis, helper));
            _tangentB = Vector3.Normalize(Vector3.Cross(_axis, _tangentA));

            // Keep mounted/upper vertices anchored at weight 0, blend smoothly across a short knot
            // zone, and hold the hanging body (e.g. both dice cubes) at weight 1.0 (100% rigid!).
            float maxProj = 0f;
            for (int i = 0; i < n; i++)
            {
                float proj = Vector3.Dot(_rest[i] - _pivot, _axis);
                if (proj > maxProj) maxProj = proj;
            }

            float rampLen = Math.Max(1e-3f, Math.Min(maxProj * 0.22f, armLen * 0.35f));
            for (int i = 0; i < n; i++)
            {
                if (data.Mass[i] <= 0.00001f)
                {
                    _bendWeight[i] = 0f;
                    continue;
                }

                float proj = Vector3.Dot(_rest[i] - _pivot, _axis);
                if (proj <= 0f)
                {
                    _bendWeight[i] = 0f;
                }
                else if (proj >= rampLen)
                {
                    _bendWeight[i] = 1f;
                }
                else
                {
                    float t = proj / rampLen;
                    _bendWeight[i] = t * t * (3f - 2f * t); // smoothstep
                }
            }
        }

        public bool Step(double timeSeconds, Matrix4x4 localWorld)
        {
            if (double.IsNaN(_lastTime))
            {
                _lastTime = timeSeconds;
                return false;
            }

            double rawDt = timeSeconds - _lastTime;
            _lastTime = timeSeconds;
            if (rawDt <= 0.0001 || rawDt > 0.25) return false;

            float dt = (float)Math.Clamp(rawDt, 1.0 / 240.0, 1.0 / 30.0);

            // Cache local gravity vector once (localWorld is immutable for the binding's lifetime).
            if (!_hasLocalGrav)
            {
                Matrix4x4.Invert(localWorld, out var invWorld);
                var g = Vector3.TransformNormal(new Vector3(0f, -1f, 0f), invWorld);
                _localGrav = g.LengthSquared() > 1e-8f ? Vector3.Normalize(g) : new Vector3(0f, -1f, 0f);
                _hasLocalGrav = true;
            }
            var localGrav = _localGrav;

            float worldSwayA = MathF.Sin((float)(timeSeconds * 1.15 + _phaseSeed)) * 0.19f +
                               MathF.Sin((float)(timeSeconds * 2.10 + _phaseSeed * 1.6)) * 0.05f;
            float worldSwayB = MathF.Cos((float)(timeSeconds * 0.90 + _phaseSeed * 0.7)) * 0.13f;

            // Bias resting lean slightly toward gravity (capped so props never clip awkwardly into mounts).
            float gravBiasA = Math.Clamp(Vector3.Dot(localGrav, _tangentA) * 0.22f, -0.26f, 0.26f);
            float gravBiasB = Math.Clamp(Vector3.Dot(localGrav, _tangentB) * 0.22f, -0.26f, 0.26f);

            float targetA = gravBiasA + worldSwayA;
            float targetB = gravBiasB + worldSwayB;

            // Critically damped spring-pendulum integration (calm, silky smooth, zero blur).
            const float stiffness = 11.0f;
            const float damping = 3.2f;
            _velA += ((targetA - _angleA) * stiffness - _velA * damping) * dt;
            _velB += ((targetB - _angleB) * stiffness - _velB * damping) * dt;
            _angleA = Math.Clamp(_angleA + _velA * dt, -0.52f, 0.52f);
            _angleB = Math.Clamp(_angleB + _velB * dt, -0.52f, 0.52f);

            var fullRot =
                Quaternion.CreateFromAxisAngle(_tangentB, _angleA) *
                Quaternion.CreateFromAxisAngle(_tangentA, -_angleB);
            _currentRot = fullRot;

            int n = _pos.Length;
            for (int i = 0; i < n; i++)
            {
                float w = _bendWeight[i];
                if (w <= 0f)
                {
                    _pos[i] = _rest[i];
                    continue;
                }

                var rel = _rest[i] - _pivot;
                var q = w >= 0.999f ? fullRot : Quaternion.Slerp(Quaternion.Identity, fullRot, w);
                _pos[i] = _pivot + Vector3.Transform(rel, q);
            }
            return true;
        }
    }
}
