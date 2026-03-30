// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Windows;

namespace PowerOCR.Models;

internal sealed class ScreenTextLine
{
    public string Text { get; init; } = string.Empty;

    public Rect Bounds { get; init; }

    public IReadOnlyList<ScreenTextWord> Words { get; init; } = [];
}
