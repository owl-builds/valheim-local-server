using System.Windows;
using System.Windows.Media;

namespace ValheimServerPanel.Services
{
    /// <summary>
    /// Вспомогательное прикрепляемое свойство для тихой точки-индикатора на пунктах левого сайдбара.
    /// </summary>
    public static class NavBadge
    {
        public static readonly DependencyProperty AlertBrushProperty =
            DependencyProperty.RegisterAttached(
                "AlertBrush",
                typeof(Brush),
                typeof(NavBadge),
                new PropertyMetadata(null));

        public static readonly DependencyProperty HasAlertProperty =
            DependencyProperty.RegisterAttached(
                "HasAlert",
                typeof(bool),
                typeof(NavBadge),
                new PropertyMetadata(false));

        public static Brush? GetAlertBrush(DependencyObject obj) => (Brush?)obj.GetValue(AlertBrushProperty);
        public static void SetAlertBrush(DependencyObject obj, Brush? value) => obj.SetValue(AlertBrushProperty, value);

        public static bool GetHasAlert(DependencyObject obj) => (bool)obj.GetValue(HasAlertProperty);
        public static void SetHasAlert(DependencyObject obj, bool value) => obj.SetValue(HasAlertProperty, value);
    }
}
