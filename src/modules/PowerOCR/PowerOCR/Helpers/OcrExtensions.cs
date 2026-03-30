// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;

using PowerOCR.Models;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PowerOCR.Helpers
{
    internal static class OcrExtensions
    {
        private static readonly Regex RegexSpaceJoiningWord = new(@"(^[\p{L}-[\p{Lo}]]|\p{Nd}$)|.{2,}");
        private const double PreferredSearchOcrScaleFactor = 2.0;
        private const double PreferredRegionOcrScaleFactor = 1.5;

        public static void GetTextFromOcrLine(this OcrLine ocrLine, bool isSpaceJoiningOCRLang, StringBuilder text)
        {
            string normalizedText = GetNormalizedLineText(ocrLine, isSpaceJoiningOCRLang);
            if (string.IsNullOrEmpty(normalizedText))
            {
                return;
            }

            if (isSpaceJoiningOCRLang)
            {
                text.AppendLine(normalizedText);
            }
            else
            {
                _ = text.Append(normalizedText);
            }
        }

        public static async Task<string> GetRegionsTextAsTableAsync(OCROverlay passedWindow, Rectangle regionScaled, Language? language)
        {
            if (language is null)
            {
                return string.Empty;
            }

            using Bitmap bmp = ImageMethods.GetRegionAsBitmap(passedWindow, regionScaled);
            using Bitmap scaledBitmap = ScaleBitmapForOcr(bmp, PreferredRegionOcrScaleFactor);
            DpiScale dpiScale = VisualTreeHelper.GetDpi(passedWindow);
            OcrResult ocrResult = await GetOcrResultFromImageAsync(scaledBitmap, language);
            List<WordBorder> wordBorders = ResultTable.ParseOcrResultIntoWordBorders(ocrResult, dpiScale);
            return ResultTable.GetWordsAsTable(wordBorders, dpiScale, LanguageHelper.IsLanguageSpaceJoining(language));
        }

        public static async Task<string> GetRegionsTextAsTableAsync(Bitmap sourceBitmap, Rectangle regionScaled, Language? language, DpiScale dpiScale)
        {
            if (language is null)
            {
                return string.Empty;
            }

            using Bitmap bmp = ImageMethods.GetRegionAsBitmap(sourceBitmap, regionScaled);
            using Bitmap scaledBitmap = ScaleBitmapForOcr(bmp, PreferredRegionOcrScaleFactor);
            OcrResult ocrResult = await GetOcrResultFromImageAsync(scaledBitmap, language);
            List<WordBorder> wordBorders = ResultTable.ParseOcrResultIntoWordBorders(ocrResult, dpiScale);
            return ResultTable.GetWordsAsTable(wordBorders, dpiScale, LanguageHelper.IsLanguageSpaceJoining(language));
        }

        internal static async Task<List<ScreenTextLine>> GetSearchableLinesAsync(Bitmap bitmap, Language language, DpiScale dpiScale)
        {
            bool isSpaceJoiningLanguage = LanguageHelper.IsLanguageSpaceJoining(language);
            List<ScreenTextLine> mergedLines = new();

            double baseScaleFactor = ImageMethods.GetPreferredOcrScale(bitmap, PreferredSearchOcrScaleFactor);
            using Bitmap baseBitmap = Math.Abs(baseScaleFactor - 1.0) > double.Epsilon ? ImageMethods.ScaleBitmapUniform(bitmap, baseScaleFactor) : new Bitmap(bitmap);
            OcrResult baseOcrResult = await GetOcrResultFromImageAsync(baseBitmap, language);
            MergeSearchableLines(mergedLines, baseOcrResult, isSpaceJoiningLanguage, baseScaleFactor, dpiScale);

            return mergedLines
                .OrderBy(line => line.Bounds.Top)
                .ThenBy(line => line.Bounds.Left)
                .ToList();
        }

        private static ScreenTextLine? BuildSearchableLine(OcrLine line, bool isSpaceJoiningLanguage, double scaleFactor, DpiScale dpiScale)
        {
            if (line.Words.Count == 0)
            {
                return null;
            }

            string lineText = GetNormalizedLineText(line, isSpaceJoiningLanguage);
            List<ScreenTextWord>? words = TryMapWordsToLineText(line, lineText, scaleFactor, dpiScale);

            if (words is null)
            {
                (lineText, words) = BuildFallbackLineText(line, isSpaceJoiningLanguage, scaleFactor, dpiScale);
            }

            if (words.Count == 0)
            {
                return null;
            }

            Rect bounds = words[0].Bounds;
            foreach (ScreenTextWord word in words.Skip(1))
            {
                bounds.Union(word.Bounds);
            }

            return new ScreenTextLine
            {
                Text = lineText,
                Bounds = bounds,
                Words = words,
            };
        }

        private static void MergeSearchableLines(List<ScreenTextLine> mergedLines, OcrResult ocrResult, bool isSpaceJoiningLanguage, double scaleFactor, DpiScale dpiScale)
        {
            foreach (ScreenTextLine line in ocrResult.Lines
                .Select(ocrLine => BuildSearchableLine(ocrLine, isSpaceJoiningLanguage, scaleFactor, dpiScale))
                .Where(line => line is not null)
                .Cast<ScreenTextLine>())
            {
                MergeSearchableLine(mergedLines, line);
            }
        }

        private static string GetNormalizedLineText(OcrLine line, bool isSpaceJoiningLanguage)
        {
            if (isSpaceJoiningLanguage)
            {
                return line.Text.Trim();
            }

            StringBuilder text = new();
            bool isFirstWord = true;
            bool isPrevWordSpaceJoining = false;

            foreach (OcrWord ocrWord in line.Words)
            {
                string wordText = ocrWord.Text.Trim();
                if (string.IsNullOrEmpty(wordText))
                {
                    continue;
                }

                bool isThisWordSpaceJoining = RegexSpaceJoiningWord.IsMatch(wordText);
                if (!isFirstWord && (isThisWordSpaceJoining || isPrevWordSpaceJoining))
                {
                    text.Append(' ');
                }

                text.Append(wordText);
                isFirstWord = false;
                isPrevWordSpaceJoining = isThisWordSpaceJoining;
            }

            return text.ToString();
        }

        private static List<ScreenTextWord>? TryMapWordsToLineText(OcrLine line, string lineText, double scaleFactor, DpiScale dpiScale)
        {
            if (string.IsNullOrEmpty(lineText))
            {
                return null;
            }

            List<ScreenTextWord> words = new();
            int searchCursor = 0;

            foreach (OcrWord ocrWord in line.Words)
            {
                string wordText = ocrWord.Text.Trim();
                if (string.IsNullOrEmpty(wordText))
                {
                    continue;
                }

                int startIndex = lineText.IndexOf(wordText, searchCursor, StringComparison.CurrentCultureIgnoreCase);
                if (startIndex < 0)
                {
                    return null;
                }

                words.Add(new ScreenTextWord
                {
                    Text = wordText,
                    Bounds = NormalizeBounds(ocrWord.BoundingRect, scaleFactor, dpiScale),
                    StartIndex = startIndex,
                });

                searchCursor = startIndex + wordText.Length;
            }

            return words.Count == 0 ? null : words;
        }

        private static (string Text, List<ScreenTextWord> Words) BuildFallbackLineText(OcrLine line, bool isSpaceJoiningLanguage, double scaleFactor, DpiScale dpiScale)
        {
            List<ScreenTextWord> words = new();
            StringBuilder text = new();
            bool isFirstWord = true;
            bool isPrevWordSpaceJoining = false;

            foreach (OcrWord ocrWord in line.Words)
            {
                string wordText = ocrWord.Text.Trim();
                if (string.IsNullOrEmpty(wordText))
                {
                    continue;
                }

                bool shouldInsertSpace;
                if (isSpaceJoiningLanguage)
                {
                    shouldInsertSpace = !isFirstWord;
                }
                else
                {
                    bool isThisWordSpaceJoining = RegexSpaceJoiningWord.IsMatch(wordText);
                    shouldInsertSpace = !isFirstWord && (isThisWordSpaceJoining || isPrevWordSpaceJoining);
                    isPrevWordSpaceJoining = isThisWordSpaceJoining;
                }

                if (shouldInsertSpace)
                {
                    text.Append(' ');
                }

                int startIndex = text.Length;
                text.Append(wordText);

                words.Add(new ScreenTextWord
                {
                    Text = wordText,
                    Bounds = NormalizeBounds(ocrWord.BoundingRect, scaleFactor, dpiScale),
                    StartIndex = startIndex,
                });

                isFirstWord = false;
            }

            return (text.ToString(), words);
        }

        private static Rect NormalizeBounds(Windows.Foundation.Rect bounds, double scaleFactor, DpiScale dpiScale)
        {
            double left = bounds.Left / scaleFactor / dpiScale.DpiScaleX;
            double top = bounds.Top / scaleFactor / dpiScale.DpiScaleY;
            double right = bounds.Right / scaleFactor / dpiScale.DpiScaleX;
            double bottom = bounds.Bottom / scaleFactor / dpiScale.DpiScaleY;

            return new Rect(left, top, Math.Max(0, right - left), Math.Max(0, bottom - top));
        }

        internal static async Task<OcrResult> GetOcrResultFromImageAsync(Bitmap bmp, Language language)
        {
            await using MemoryStream memoryStream = new();
            using WrappingStream wrappingStream = new(memoryStream);

            bmp.Save(wrappingStream, ImageFormat.Bmp);
            wrappingStream.Position = 0;

            BitmapDecoder bmpDecoder = await BitmapDecoder.CreateAsync(wrappingStream.AsRandomAccessStream());
            SoftwareBitmap softwareBmp = await bmpDecoder.GetSoftwareBitmapAsync();

            await memoryStream.DisposeAsync();
            await wrappingStream.DisposeAsync();

            OcrEngine ocrEngine = OcrEngine.TryCreateFromLanguage(language);
            return await ocrEngine.RecognizeAsync(softwareBmp);
        }

        private static void MergeSearchableLine(List<ScreenTextLine> mergedLines, ScreenTextLine candidateLine)
        {
            for (int index = 0; index < mergedLines.Count; index++)
            {
                if (!AreLikelySameLine(mergedLines[index].Bounds, candidateLine.Bounds))
                {
                    continue;
                }

                if (GetSearchableLineQuality(candidateLine) > GetSearchableLineQuality(mergedLines[index]))
                {
                    mergedLines[index] = candidateLine;
                }

                return;
            }

            mergedLines.Add(candidateLine);
        }

        private static bool AreLikelySameLine(Rect firstBounds, Rect secondBounds)
        {
            double horizontalOverlap = Math.Max(0, Math.Min(firstBounds.Right, secondBounds.Right) - Math.Max(firstBounds.Left, secondBounds.Left));
            double verticalOverlap = Math.Max(0, Math.Min(firstBounds.Bottom, secondBounds.Bottom) - Math.Max(firstBounds.Top, secondBounds.Top));
            double normalizedHorizontalOverlap = Math.Min(firstBounds.Width, secondBounds.Width) > 0
                ? horizontalOverlap / Math.Min(firstBounds.Width, secondBounds.Width)
                : 0;
            double normalizedVerticalOverlap = Math.Min(firstBounds.Height, secondBounds.Height) > 0
                ? verticalOverlap / Math.Min(firstBounds.Height, secondBounds.Height)
                : 0;

            return normalizedHorizontalOverlap >= 0.35 && normalizedVerticalOverlap >= 0.6;
        }

        private static int GetSearchableLineQuality(ScreenTextLine line)
        {
            return GetRecognizedTextQualityScore(line.Text) + (line.Words.Count * 3);
        }

        private static int GetRecognizedTextQualityScore(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                return int.MinValue;
            }

            int letterOrDigitCount = text.Count(char.IsLetterOrDigit);
            int punctuationCount = text.Count(character => char.IsPunctuation(character) || char.IsSymbol(character));
            int whitespaceCount = text.Count(char.IsWhiteSpace);
            int lineCount = text.Split(ImageMethods.Separator, StringSplitOptions.RemoveEmptyEntries).Length;

            return (letterOrDigitCount * 4) + (lineCount * 6) + whitespaceCount - (punctuationCount * 3);
        }

        private static Bitmap ScaleBitmapForOcr(Bitmap bitmap, double preferredScaleFactor)
        {
            double scaleFactor = ImageMethods.GetPreferredOcrScale(bitmap, preferredScaleFactor);
            return Math.Abs(scaleFactor - 1.0) > double.Epsilon ? ImageMethods.ScaleBitmapUniform(bitmap, scaleFactor) : new Bitmap(bitmap);
        }
    }
}
