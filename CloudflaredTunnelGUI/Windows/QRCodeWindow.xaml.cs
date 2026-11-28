using System;
using System.Drawing; // Bitmap from System.Drawing, not System.Drawing.Common
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using QRCoder;

namespace CloudflaredTunnelGUI.Windows
{
    public partial class QRCodeWindow : Window
    {
        private Bitmap currentQRBitmap;
        private string currentUrl;

        public QRCodeWindow(string url, string profileName)
        {
            InitializeComponent();
            currentUrl = url;
            TitleText.Text = string.Format("QR Code - {0}", profileName);
            UrlText.Text = url;
            GenerateQRCode(url);
        }

        private void GenerateQRCode(string url)
        {
            try
            {
                // Ensure proper URL format
                if (!url.StartsWith("http://") && !url.StartsWith("https://"))
                {
                    url = url.StartsWith("//") ? "https:" + url : "https://" + url;
                }

                // Generate QR Code
                QRCodeGenerator qrGenerator = new QRCodeGenerator();
                QRCodeData qrCodeData = qrGenerator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
                QRCode qrCode = new QRCode(qrCodeData);

                // Create QR code bitmap with optimal settings
                Bitmap qrBitmap = qrCode.GetGraphic(
                    pixelsPerModule: 20,        // Large modules for clear scanning
                    darkColor: Color.Black,     // Pure black
                    lightColor: Color.White,    // Pure white
                    drawQuietZones: true        // Essential quiet zones
                );

                // Add extra border to ensure quiet zones
                currentQRBitmap = AddBorderToQR(qrBitmap, 40);
                qrBitmap.Dispose();

                // Convert to WPF image and display
                BitmapImage wpfImage = ConvertBitmapToWpfImage(currentQRBitmap);
                QrCodeImage.Source = wpfImage;

                // Log for debugging
                System.Diagnostics.Debug.WriteLine($"QR Code generated for URL: {url}");
                System.Diagnostics.Debug.WriteLine($"QR Code size: {currentQRBitmap.Width}x{currentQRBitmap.Height}");
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Error generating QR code: {ex.Message}",
                    "QR Code Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
        }

        private Bitmap AddBorderToQR(Bitmap originalQR, int borderSize)
        {
            // Calculate new dimensions
            int newWidth = originalQR.Width + (borderSize * 2);
            int newHeight = originalQR.Height + (borderSize * 2);

            // Create new bitmap with border
            Bitmap borderedQR = new Bitmap(newWidth, newHeight, PixelFormat.Format24bppRgb);

            using (Graphics graphics = Graphics.FromImage(borderedQR))
            {
                // Set high quality rendering
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                graphics.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;

                // Fill background with white
                graphics.Clear(Color.White);

                // Draw QR code in center
                graphics.DrawImage(originalQR, borderSize, borderSize, originalQR.Width, originalQR.Height);
            }

            return borderedQR;
        }

        private BitmapImage ConvertBitmapToWpfImage(Bitmap bitmap)
        {
            using (MemoryStream stream = new MemoryStream())
            {
                // Save bitmap to stream with high quality
                bitmap.Save(stream, ImageFormat.Png);
                stream.Position = 0;

                // Create WPF BitmapImage
                BitmapImage bitmapImage = new BitmapImage();
                bitmapImage.BeginInit();
                bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
                bitmapImage.StreamSource = stream;
                bitmapImage.EndInit();
                bitmapImage.Freeze(); // Make it cross-thread accessible

                return bitmapImage;
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (currentQRBitmap != null)
                {
                    SaveFileDialog saveDialog = new SaveFileDialog
                    {
                        Filter = "PNG Image|*.png|Bitmap Image|*.bmp|JPEG Image|*.jpg",
                        DefaultExt = "png",
                        FileName = "QRCode_" + DateTime.Now.ToString("yyyyMMdd_HHmmss")
                    };

                    if (saveDialog.ShowDialog() == true)
                    {
                        ImageFormat format = ImageFormat.Png;
                        string extension = Path.GetExtension(saveDialog.FileName).ToLower();

                        switch (extension)
                        {
                            case ".bmp":
                                format = ImageFormat.Bmp;
                                break;
                            case ".jpg":
                            case ".jpeg":
                                format = ImageFormat.Jpeg;
                                break;
                            default:
                                format = ImageFormat.Png;
                                break;
                        }

                        currentQRBitmap.Save(saveDialog.FileName, format);
                        MessageBox.Show("QR Code saved successfully!", "Save Complete",
                                      MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error saving QR code: {ex.Message}", "Save Error",
                              MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            this.Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            // Clean up bitmap resources
            currentQRBitmap?.Dispose();
            base.OnClosed(e);
        }

        // Test method - you can call this to verify QR content
        private void TestQRCode_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show($"QR Code contains:\n{currentUrl}", "QR Code Content",
                          MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
