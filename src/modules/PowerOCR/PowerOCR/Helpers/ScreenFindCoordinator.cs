// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Linq;

namespace PowerOCR.Helpers;

internal static class ScreenFindCoordinator
{
    private static readonly List<OCROverlay> Overlays = new();
    private static string currentQuery = string.Empty;
    private static int activeMatchIndex = -1;

    internal static void RegisterOverlay(OCROverlay overlay)
    {
        if (!Overlays.Contains(overlay))
        {
            Overlays.Add(overlay);
        }

        RefreshMatches();
    }

    internal static void UnregisterOverlay(OCROverlay overlay)
    {
        _ = Overlays.Remove(overlay);

        if (Overlays.Count == 0)
        {
            ResetSession();
            return;
        }

        RefreshMatches();
    }

    internal static void ResetSession()
    {
        Overlays.Clear();
        currentQuery = string.Empty;
        activeMatchIndex = -1;
    }

    internal static void NotifyQueryChanged(string query)
    {
        currentQuery = query ?? string.Empty;
        activeMatchIndex = -1;
        RefreshMatches();
    }

    internal static void NotifySearchDataReady()
    {
        RefreshMatches();
    }

    internal static void NavigateMatches(int direction)
    {
        var orderedOverlays = GetOrderedOverlays();
        int totalMatches = orderedOverlays.Sum(overlay => overlay.MatchCount);
        if (totalMatches == 0)
        {
            return;
        }

        if (activeMatchIndex < 0)
        {
            activeMatchIndex = direction < 0 ? totalMatches - 1 : 0;
        }
        else
        {
            activeMatchIndex = (activeMatchIndex + direction + totalMatches) % totalMatches;
        }

        ApplyActiveMatchAndSummary(orderedOverlays, totalMatches);
    }

    internal static bool CopyActiveMatch()
    {
        foreach (var overlay in GetOrderedOverlays())
        {
            if (overlay.TryCopyActiveSearchMatch())
            {
                return true;
            }
        }

        return false;
    }

    internal static void FocusSearchHost()
    {
        GetOrderedOverlays()
            .FirstOrDefault(overlay => overlay.IsSearchHostOverlay)?
            .FocusSearchBox();
    }

    private static void RefreshMatches()
    {
        var orderedOverlays = GetOrderedOverlays();
        int totalMatches = 0;
        bool includeApproximateCandidates = !string.IsNullOrWhiteSpace(currentQuery);

        foreach (var overlay in orderedOverlays)
        {
            totalMatches += overlay.RefreshSearchMatches(currentQuery, includeApproximateCandidates);
        }

        if (string.IsNullOrWhiteSpace(currentQuery) || totalMatches == 0)
        {
            activeMatchIndex = -1;
        }
        else if (activeMatchIndex < 0 || activeMatchIndex >= totalMatches)
        {
            activeMatchIndex = 0;
        }

        ApplyActiveMatchAndSummary(orderedOverlays, totalMatches);
    }

    private static void ApplyActiveMatchAndSummary(IReadOnlyList<OCROverlay> orderedOverlays, int totalMatches)
    {
        int matchOffset = 0;

        foreach (var overlay in orderedOverlays)
        {
            overlay.SetActiveMatchIndex(activeMatchIndex - matchOffset);
            matchOffset += overlay.MatchCount;
        }

        int activeDisplayIndex = activeMatchIndex >= 0 ? activeMatchIndex + 1 : 0;
        foreach (var overlay in orderedOverlays)
        {
            overlay.UpdateSearchSummary(currentQuery, totalMatches, activeDisplayIndex);
        }
    }

    private static List<OCROverlay> GetOrderedOverlays()
    {
        return Overlays
            .OrderBy(overlay => overlay.GetScreenRectangle().Top)
            .ThenBy(overlay => overlay.GetScreenRectangle().Left)
            .ToList();
    }
}
