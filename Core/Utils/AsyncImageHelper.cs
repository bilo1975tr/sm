using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using StreamMesh.Converters;

namespace StreamMesh.Core.Utils
{
    public static class AsyncImageHelper
    {
        public static readonly DependencyProperty ImageUrlProperty =
            DependencyProperty.RegisterAttached(
                "ImageUrl",
                typeof(string),
                typeof(AsyncImageHelper),
                new PropertyMetadata(null, OnImageUrlChanged));

        private static readonly DependencyProperty LoadTokenProperty =
            DependencyProperty.RegisterAttached(
                "LoadToken",
                typeof(long),
                typeof(AsyncImageHelper),
                new PropertyMetadata(0L));

        private static long _globalSequence = 0;

        public static string? GetImageUrl(DependencyObject obj) => (string?)obj.GetValue(ImageUrlProperty);
        public static void SetImageUrl(DependencyObject obj, string? value) => obj.SetValue(ImageUrlProperty, value);

        private static void OnImageUrlChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not System.Windows.Controls.Image image) return;

            string? url = e.NewValue as string;
            long token = Interlocked.Increment(ref _globalSequence);
            image.SetValue(LoadTokenProperty, token);

            if (string.IsNullOrWhiteSpace(url))
            {
                image.Source = null;
                return;
            }

            var cached = LogoCacheConverter.TryGetMemoryCached(url);
            if (cached != null)
            {
                image.Source = cached;
                return;
            }

            image.Source = null;

            _ = Task.Run(async () =>
            {
                var bmp = await LogoCacheConverter.LoadFrozenBitmapAsync(url).ConfigureAwait(false);
                if (bmp == null) return;

                try
                {
                    await image.Dispatcher.InvokeAsync(() =>
                    {
                        if ((long)image.GetValue(LoadTokenProperty) == token &&
                            string.Equals(GetImageUrl(image), url, StringComparison.Ordinal))
                        {
                            image.Source = bmp;
                        }
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
                catch { }
            });
        }
    }
}
