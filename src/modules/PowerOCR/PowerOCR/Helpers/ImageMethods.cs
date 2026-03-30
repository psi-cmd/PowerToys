// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

using PowerOCR.Helpers;
using PowerOCR.Models;
using Windows.Globalization;
using Windows.Media.Ocr;

namespace PowerOCR;

internal sealed class ImageMethods
{
    private const int ClickCaptureHalfWidth = 320;
    private const int ClickCaptureHalfHeight = 120;

    internal static Bitmap CaptureScreenBitmap(Rectangle screenRectangle)
    {
        Bitmap bmp = new(screenRectangle.Width, screenRectangle.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);

        g.CopyFromScreen(screenRectangle.Left, screenRectangle.Top, 0, 0, bmp.Size, CopyPixelOperation.SourceCopy);
        return bmp;
    }

    internal static Bitmap PadImage(Bitmap image, int minW = 64, int minH = 64)
    {
        if (image.Height >= minH && image.Width >= minW)
        {
            return image;
        }

        int width = Math.Max(image.Width + 16, minW + 16);
        int height = Math.Max(image.Height + 16, minH + 16);

        Bitmap destination = new(width, height, image.PixelFormat);
        using Graphics gd = Graphics.FromImage(destination);

        gd.Clear(image.GetPixel(0, 0));
        gd.DrawImageUnscaled(image, 8, 8);

        return destination;
    }

    internal static Bitmap GetRegionAsBitmap(OCROverlay passedWindow, Rectangle selectedRegion)
    {
        Rectangle screenRectangle = passedWindow.GetScreenRectangle();
        using Bitmap sourceBitmap = CaptureScreenBitmap(screenRectangle);
        return GetRegionAsBitmap(sourceBitmap, selectedRegion);
    }

    internal static Bitmap GetRegionAsBitmap(Bitmap sourceBitmap, Rectangle selectedRegion, bool padResult = true)
    {
        Rectangle safeRegion = Rectangle.Intersect(new Rectangle(System.Drawing.Point.Empty, sourceBitmap.Size), selectedRegion);
        if (safeRegion.Width <= 0 || safeRegion.Height <= 0)
        {
            safeRegion = new Rectangle(0, 0, 1, 1);
        }

        Bitmap bmp = new(safeRegion.Width, safeRegion.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(bmp);
        g.DrawImage(sourceBitmap, new Rectangle(0, 0, safeRegion.Width, safeRegion.Height), safeRegion, GraphicsUnit.Pixel);

        if (!padResult)
        {
            return bmp;
        }

        Bitmap paddedBitmap = PadImage(bmp);
        if (!ReferenceEquals(paddedBitmap, bmp))
        {
            bmp.Dispose();
        }

        return paddedBitmap;
    }

    internal static async Task<string> GetRegionsText(OCROverlay? passedWindow, Rectangle selectedRegion, Language? preferredLanguage)
    {
        if (passedWindow is null)
        {
            return string.Empty;
        }

        using Bitmap bmp = GetRegionAsBitmap(passedWindow, selectedRegion);
        string? resultText = await ExtractText(bmp, preferredLanguage);

        return resultText != null ? resultText.Trim() : string.Empty;
    }

    internal static async Task<string> GetRegionsText(Bitmap sourceBitmap, Rectangle selectedRegion, Language? preferredLanguage)
    {
        using Bitmap bmp = GetRegionAsBitmap(sourceBitmap, selectedRegion);
        string? resultText = await ExtractText(bmp, preferredLanguage);

        return resultText != null ? resultText.Trim() : string.Empty;
    }

    internal static async Task<string> GetClickedWord(OCROverlay passedWindow, System.Windows.Point clickedPoint, Language? preferredLanguage)
    {
        Rectangle screenRectangle = passedWindow.GetScreenRectangle();
        using Bitmap sourceBitmap = CaptureScreenBitmap(screenRectangle);
        return await GetClickedWord(sourceBitmap, clickedPoint, preferredLanguage);
    }

    internal static async Task<string> GetClickedWord(Bitmap sourceBitmap, System.Windows.Point clickedPoint, Language? preferredLanguage)
    {
        Rectangle clickRegion = new(
            Math.Max(0, (int)clickedPoint.X - ClickCaptureHalfWidth),
            Math.Max(0, (int)clickedPoint.Y - ClickCaptureHalfHeight),
            Math.Min(sourceBitmap.Width, ClickCaptureHalfWidth * 2),
            Math.Min(sourceBitmap.Height, ClickCaptureHalfHeight * 2));

        if (clickRegion.Right > sourceBitmap.Width)
        {
            clickRegion.X = Math.Max(0, sourceBitmap.Width - clickRegion.Width);
        }

        if (clickRegion.Bottom > sourceBitmap.Height)
        {
            clickRegion.Y = Math.Max(0, sourceBitmap.Height - clickRegion.Height);
        }

        using Bitmap croppedBitmap = GetRegionAsBitmap(sourceBitmap, clickRegion, false);
        System.Windows.Point adjustedPoint = new(clickedPoint.X - clickRegion.Left, clickedPoint.Y - clickRegion.Top);
        string resultText = await ExtractText(croppedBitmap, preferredLanguage, adjustedPoint);
        return resultText.Trim();
    }

    internal static readonly char[] Separator = new char[] { '\n', '\r' };

    public static async Task<string> ExtractText(Bitmap bmp, Language? preferredLanguage, System.Windows.Point? singlePoint = null)
    {
        Language? selectedLanguage = preferredLanguage ?? GetOCRLanguage();
        if (selectedLanguage == null)
        {
            return string.Empty;
        }

        XmlLanguage lang = XmlLanguage.GetLanguage(selectedLanguage.LanguageTag);
        CultureInfo culture = lang.GetEquivalentCulture();

        bool isSpaceJoiningLang = LanguageHelper.IsLanguageSpaceJoining(selectedLanguage);
        double scaleFactor = singlePoint is null ? GetPreferredOcrScale(bmp, 1.5) : 1.0;
        using Bitmap scaledBitmap = Math.Abs(scaleFactor - 1.0) > double.Epsilon ? ScaleBitmapUniform(bmp, scaleFactor) : new Bitmap(bmp);
        OcrResult ocrResult = await OcrExtensions.GetOcrResultFromImageAsync(scaledBitmap, selectedLanguage);
        string extractedText = ExtractTextFromOcrResult(ocrResult, isSpaceJoiningLang, singlePoint, scaleFactor);

        if (culture.TextInfo.IsRightToLeft)
        {
            return ConvertToRightToLeftDisplayOrder(extractedText);
        }

        return extractedText;
    }

    public static Bitmap ScaleBitmapUniform(Bitmap passedBitmap, double scale)
    {
        using MemoryStream memoryStream = new();
        using WrappingStream wrappingStream = new(memoryStream);
        passedBitmap.Save(wrappingStream, ImageFormat.Bmp);
        wrappingStream.Position = 0;
        BitmapImage bitmapImage = new();
        bitmapImage.BeginInit();
        bitmapImage.StreamSource = wrappingStream;
        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
        bitmapImage.EndInit();
        bitmapImage.Freeze();
        TransformedBitmap transformedBmp = new();
        transformedBmp.BeginInit();
        transformedBmp.Source = bitmapImage;
        transformedBmp.Transform = new ScaleTransform(scale, scale);
        transformedBmp.EndInit();
        transformedBmp.Freeze();

        memoryStream.Dispose();
        wrappingStream.Dispose();
        GC.Collect();
        return BitmapSourceToBitmap(transformedBmp);
    }

    public static Bitmap BitmapSourceToBitmap(BitmapSource source)
    {
        Bitmap bmp = new(
          source.PixelWidth,
          source.PixelHeight,
          System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        BitmapData data = bmp.LockBits(
          new Rectangle(System.Drawing.Point.Empty, bmp.Size),
          ImageLockMode.WriteOnly,
          System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        source.CopyPixels(
          Int32Rect.Empty,
          data.Scan0,
          data.Height * data.Stride,
          data.Stride);
        bmp.UnlockBits(data);
        GC.Collect();
        return bmp;
    }

    internal static BitmapImage BitmapToImageSource(Bitmap bitmap)
    {
        using MemoryStream memoryStream = new();
        using WrappingStream wrappingStream = new(memoryStream);

        bitmap.Save(wrappingStream, ImageFormat.Bmp);
        wrappingStream.Position = 0;
        BitmapImage bitmapImage = new();
        bitmapImage.BeginInit();
        bitmapImage.StreamSource = wrappingStream;
        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
        bitmapImage.EndInit();
        bitmapImage.Freeze();

        memoryStream.Dispose();
        wrappingStream.Dispose();
        GC.Collect();
        return bitmapImage;
    }

    public static Language? GetOCRLanguage()
    {
        string inputLang = InputLanguageManager.Current.CurrentInputLanguage.Name;

        Language? selectedLanguage = new(inputLang);
        List<Language> possibleOcrLanguages = OcrEngine.AvailableRecognizerLanguages.ToList();

        if (possibleOcrLanguages.Count < 1)
        {
            MessageBox.Show("No possible OCR languages are installed.", "Text Grab");
            return null;
        }

        if (possibleOcrLanguages.All(l => l.LanguageTag != selectedLanguage.LanguageTag))
        {
            List<Language>? similarLanguages = possibleOcrLanguages.Where(
                la => la.AbbreviatedName == selectedLanguage.AbbreviatedName).ToList();

            if (similarLanguages != null)
            {
                selectedLanguage = similarLanguages.Count > 0
                    ? similarLanguages.FirstOrDefault()
                    : possibleOcrLanguages.FirstOrDefault();
            }
        }

        return selectedLanguage;
    }

    internal static double GetPreferredOcrScale(Bitmap bitmap, double preferredScaleFactor)
    {
        int maxDimension = (int)OcrEngine.MaxImageDimension;
        double maxScaleFactor = Math.Min((double)maxDimension / bitmap.Width, (double)maxDimension / bitmap.Height);
        double scaleFactor = Math.Min(preferredScaleFactor, maxScaleFactor);
        if (double.IsNaN(scaleFactor) || double.IsInfinity(scaleFactor) || scaleFactor <= 0)
        {
            return 1.0;
        }

        return scaleFactor;
    }

    private static string ExtractTextFromOcrResult(OcrResult ocrResult, bool isSpaceJoiningLang, System.Windows.Point? singlePoint, double scaleFactor)
    {
        StringBuilder text = new();

        if (singlePoint == null)
        {
            foreach (OcrLine ocrLine in ocrResult.Lines)
            {
                ocrLine.GetTextFromOcrLine(isSpaceJoiningLang, text);
            }
        }
        else
        {
            Windows.Foundation.Point scaledPoint = new(singlePoint.Value.X * scaleFactor, singlePoint.Value.Y * scaleFactor);
            foreach (OcrLine ocrLine in ocrResult.Lines)
            {
                foreach (OcrWord ocrWord in ocrLine.Words)
                {
                    if (ocrWord.BoundingRect.Contains(scaledPoint))
                    {
                        _ = text.Append(ocrWord.Text);
                    }
                }
            }
        }

        return text.ToString();
    }

    private static string ConvertToRightToLeftDisplayOrder(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string[] textListLines = text.Split(Separator);
        StringBuilder reorderedText = new();
        foreach (string textLine in textListLines)
        {
            List<string> wordArray = textLine.Split().ToList();
            wordArray.Reverse();
            _ = reorderedText.Append(string.Join(' ', wordArray));

            if (textLine.Length > 0)
            {
                _ = reorderedText.Append('\n');
            }
        }

        return reorderedText.ToString();
    }
}
