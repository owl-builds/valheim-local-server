using System.Windows;
using System.Windows.Input;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public enum ConfirmChoice
    {
        Cancel,
        Primary,
        Secondary
    }

    public partial class ConfirmDialog : Window
    {
        public ConfirmChoice Choice { get; private set; } = ConfirmChoice.Cancel;

        public ConfirmDialog(
            string title,
            string message,
            string primaryText,
            bool isDanger = false,
            string? secondaryText = null,
            string cancelText = "Отмена")
        {
            InitializeComponent();
            Title = title;
            TxtTitle.Text = title;
            TxtBody.Text = message;
            BtnPrimary.Content = primaryText;
            BtnCancel.Content = cancelText;

            if (isDanger)
                BtnPrimary.Style = (Style)FindResource("DangerButton");

            if (!string.IsNullOrWhiteSpace(secondaryText))
            {
                BtnSecondary.Content = secondaryText;
                BtnSecondary.Visibility = Visibility.Visible;
            }

            SourceInitialized += (_, _) => NativeInterop.ApplyObsidianWindowChrome(this, applyRoundedCorners: true);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    Choice = ConfirmChoice.Cancel;
                    DialogResult = false;
                    Close();
                }
            };
        }

        private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        private void BtnPrimary_Click(object sender, RoutedEventArgs e)
        {
            Choice = ConfirmChoice.Primary;
            DialogResult = true;
            Close();
        }

        private void BtnSecondary_Click(object sender, RoutedEventArgs e)
        {
            Choice = ConfirmChoice.Secondary;
            DialogResult = true;
            Close();
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Choice = ConfirmChoice.Cancel;
            DialogResult = false;
            Close();
        }
    }
}
