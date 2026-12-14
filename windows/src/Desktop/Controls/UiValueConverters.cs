using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using PhoneBridge.Desktop.Contracts;

namespace PhoneBridge.Desktop.Controls
{
    public sealed class TabIndexMatchConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value == null || parameter == null) return false;
            int current;
            int target;
            if (int.TryParse(value.ToString(), out current) && int.TryParse(parameter.ToString(), out target))
            {
                return current == target;
            }
            return false;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is bool && (bool)value && parameter != null)
            {
                int target;
                if (int.TryParse(parameter.ToString(), out target))
                {
                    return target;
                }
            }
            return Binding.DoNothing;
        }
    }

    public sealed class RoundedPercentConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is double)
            {
                return (int)Math.Round((double)value);
            }
            return 0;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    public sealed class TransferPhaseIsCompletedConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            if (value is TransferPhase)
            {
                bool completed = ((TransferPhase)value) == TransferPhase.COMPLETED;
                bool invert = parameter != null && string.Equals(parameter.ToString(), "Invert", StringComparison.OrdinalIgnoreCase);
                return (invert ? !completed : completed) ? Visibility.Visible : Visibility.Collapsed;
            }
            return Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }

    public sealed class BoolToInvertedVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool b = value is bool && (bool)value;
            return b ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return Binding.DoNothing;
        }
    }
}
