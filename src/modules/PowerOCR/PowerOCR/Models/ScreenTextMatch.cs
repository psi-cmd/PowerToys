// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Windows;

namespace PowerOCR.Models;

internal sealed class ScreenTextMatch
{
    public string Text { get; init; } = string.Empty;

    public Rect Bounds { get; init; }

    public int StartIndex { get; init; }

    public int Length { get; init; }

    public int Distance { get; init; }
}
