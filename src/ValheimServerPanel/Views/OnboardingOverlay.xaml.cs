using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using ValheimServerPanel.Services;

namespace ValheimServerPanel.Views
{
    public partial class OnboardingOverlay : UserControl
    {
        private OnboardingService? _service;
        private IReadOnlyList<OnboardingStep> _steps = Array.Empty<OnboardingStep>();
        private int _currentIndex;

        public event Action? OnboardingFinished;

        public OnboardingOverlay()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Запускает пошаговый онбординг-тур (6 карточек).
        /// При forceShow = false проверяет флаг завершения в ui_state.json.
        /// </summary>
        public void StartTour(OnboardingService service, bool forceShow = false, bool isSelfTestMode = false)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            if (isSelfTestMode)
                return;

            if (!forceShow && !_service.ShouldShowOnStartup(isSelfTestMode: false))
                return;

            _steps = _service.Steps;
            if (_steps.Count == 0)
                return;

            _currentIndex = 0;
            RenderStep();
            Visibility = Visibility.Visible;
            Focus();
        }

        public void HideOverlay()
        {
            Visibility = Visibility.Collapsed;
        }

        private void RenderStep()
        {
            if (_steps.Count == 0) return;

            _currentIndex = Math.Clamp(_currentIndex, 0, _steps.Count - 1);
            var step = _steps[_currentIndex];

            TxtStepBadge.Text = step.Badge;
            TxtProgressLabel.Text = $"Шаг {step.Index} из {_steps.Count}";
            TxtStepTitle.Text = step.Title;
            TxtStepSummary.Text = step.Summary;
            TxtStepTip.Text = step.TipText;

            IconStepPath.Data = Geometry.Parse(GetIconGeometryData(step.IconKind));

            // 6 сегментов прогресса
            PanelProgressSegments.Children.Clear();
            Brush gold = TryRes("AccentGoldBrush", Color.FromRgb(0xC9, 0x9A, 0x49));
            Brush muted = TryRes("BorderControlBrush", Color.FromRgb(0x25, 0x2D, 0x3A));
            Brush emerald = TryRes("MetricOkBrush", Color.FromRgb(0x34, 0xD3, 0x99));
            Brush textPrimary = TryRes("TextPrimaryBrush", Color.FromRgb(0xF3, 0xF4, 0xF6));

            for (int i = 0; i < _steps.Count; i++)
            {
                var seg = new Border
                {
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                    Background = i <= _currentIndex ? gold : muted
                };
                PanelProgressSegments.Children.Add(seg);
            }

            // Пункты с изумрудными маркерами #34D399
            PanelHighlights.Children.Clear();
            for (int i = 0; i < step.Highlights.Count; i++)
            {
                var row = new Grid
                {
                    Margin = new Thickness(0, i == 0 ? 0 : 9, 0, 0)
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new Ellipse
                {
                    Width = 7,
                    Height = 7,
                    Fill = emerald,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 6, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                Grid.SetColumn(dot, 0);
                row.Children.Add(dot);

                var text = new TextBlock
                {
                    Text = step.Highlights[i],
                    FontSize = 12.8,
                    Foreground = textPrimary,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19
                };
                Grid.SetColumn(text, 1);
                row.Children.Add(text);

                PanelHighlights.Children.Add(row);
            }

            BtnPrev.IsEnabled = _currentIndex > 0;
            BtnPrev.Opacity = _currentIndex > 0 ? 1.0 : 0.45;
            bool isLast = _currentIndex == _steps.Count - 1;
            BtnNext.Content = isLast ? "Начать работу" : "Далее";
            BtnSkip.Visibility = isLast ? Visibility.Collapsed : Visibility.Visible;
        }

        private void BtnPrev_Click(object sender, RoutedEventArgs e)
        {
            if (_currentIndex > 0)
            {
                _currentIndex--;
                RenderStep();
            }
        }

        private void BtnNext_Click(object sender, RoutedEventArgs e)
        {
            if (_currentIndex < _steps.Count - 1)
            {
                _currentIndex++;
                RenderStep();
            }
            else
            {
                _service?.MarkCompleted();
                HideOverlay();
                OnboardingFinished?.Invoke();
            }
        }

        private void BtnSkip_Click(object sender, RoutedEventArgs e)
        {
            _service?.MarkSkipped(_currentIndex + 1);
            HideOverlay();
            OnboardingFinished?.Invoke();
        }

        private void OnboardingOverlay_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Visibility != Visibility.Visible)
                return;

            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                BtnSkip_Click(sender, e);
            }
            else if (e.Key == Key.Right || e.Key == Key.Enter)
            {
                e.Handled = true;
                BtnNext_Click(sender, e);
            }
            else if (e.Key == Key.Left && _currentIndex > 0)
            {
                e.Handled = true;
                BtnPrev_Click(sender, e);
            }
        }

        private static string GetIconGeometryData(string kind) => kind switch
        {
            "layout" => "M 2,3 L 22,3 L 22,21 L 2,21 Z M 8,3 L 8,21 M 16,3 L 16,21",
            "shield" => "M 12,2 L 20,5.5 L 20,11.5 C 20,16.5 16.5,20 12,22 C 7.5,20 4,16.5 4,11.5 L 4,5.5 Z M 8.5,12 L 11,14.5 L 15.5,9.5",
            "mods" => "M 14.5,4.5 L 19.5,9.5 L 10,19 L 5,19 L 5,14 Z M 12.5,6.5 L 17.5,11.5",
            "sliders" => "M 4,6 L 20,6 M 4,12 L 20,12 M 4,18 L 20,18 M 9,4 L 9,8 M 15,10 L 15,14 M 11,16 L 11,20",
            "network" => "M 12,3 A 9,9 0 1 0 12,21 A 9,9 0 1 0 12,3 M 3,12 L 21,12 M 12,3 C 15,6 15,18 12,21 M 12,3 C 9,6 9,18 12,21",
            "sparkles" => "M 12,2 L 14,9 L 21,11 L 14,13 L 12,20 L 10,13 L 3,11 L 10,9 Z",
            _ => "M 12,2 L 20,6 L 20,18 L 12,22 L 4,18 L 4,6 Z"
        };

        private static Brush TryRes(string key, Color fallback)
        {
            if (Application.Current?.TryFindResource(key) is Brush b)
                return b;
            var sb = new SolidColorBrush(fallback);
            sb.Freeze();
            return sb;
        }
    }
}
