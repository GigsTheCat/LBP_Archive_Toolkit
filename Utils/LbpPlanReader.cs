using System;
using System.Collections.Generic;
using System.Linq;

namespace LbpArchiveToolkit.Utils
{
    public sealed record LbpPlanBackdropInfo(
        List<LbpResourceRef> StaticMeshRefs,
        List<LbpResourceRef> DynamicMeshRefs)
    {
        public bool HasAnyMesh => StaticMeshRefs.Count > 0 || DynamicMeshRefs.Count > 0;
    }

    /// <summary>
    /// Minimal parser for LittleBigPlanet RPlan (.plan / PLN) resources to extract backdrop
    /// static/dynamic mesh references from the plan's dependency table (with safe fallback).
    /// </summary>
    public static class LbpPlanReader
    {
        public static LbpPlanBackdropInfo? TryParseBackdrop(byte[]? rawBytes)
        {
            var container = LbpResourceContainer.TryParse(rawBytes);
            if (container == null) return null;
            return TryParseBackdrop(container);
        }

        public static LbpPlanBackdropInfo TryParseBackdrop(LbpResourceContainer container)
        {
            var staticMeshes = container.Dependencies
                .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeStaticMesh)
                .DistinctBy(d => d.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var dynamicMeshes = container.Dependencies
                .Where(d => d.ResourceTypeId == LbpResourceContainer.ResTypeMesh)
                .DistinctBy(d => d.DisplayKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return new LbpPlanBackdropInfo(staticMeshes, dynamicMeshes);
        }
    }
}
