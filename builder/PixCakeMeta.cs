using System;
using System.IO;

namespace PixCakeMemExport
{
    // v2.5: the old cache-directory/metadata search was removed.
    // The uploaded original is mandatory; this class only turns its dimensions
    // into the preview size that PixCake 10.x uses.
    public static class PixCakeMeta
    {
        public static PreviewMeta InferFromOriginal(string originalPath, int width, int height)
        {
            if (width <= 0 || height <= 0) return null;
            int level = Math.Min(3000, Math.Max(width, height));
            if (level <= 0) return null;
            int w, h;
            if (width >= height) { w = level; h = (int)Math.Round((double)height * level / width); }
            else { h = level; w = (int)Math.Round((double)width * level / height); }
            if (w <= 0 || h <= 0) return null;
            PreviewMeta m = new PreviewMeta();
            m.FileName = Path.GetFileNameWithoutExtension(originalPath ?? "");
            m.OriginalWidth = width; m.OriginalHeight = height;
            m.CacheLevel = level; m.Width = w; m.Height = h;
            m.InfoPath = ""; m.Modified = DateTime.Now;
            return m;
        }
    }
}
