using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace BetterGenshinImpact.View.Converters;

/// <summary>
/// 布尔单选按钮绑定转换器：仅在按钮变为选中（true）时向源属性写回目标布尔值，
/// 取消选中（false）时返回 <see cref="Binding.DoNothing"/>，避免互斥单选组反向写回引发递归。
/// </summary>
[ValueConversion(typeof(bool), typeof(bool))]
public sealed class BooleanMatchConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not bool current || !TryParseParameter(parameter, out var expected))
        {
            return DependencyProperty.UnsetValue;
        }

        return current == expected;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is true && TryParseParameter(parameter, out var expected))
        {
            return expected;
        }

        return Binding.DoNothing;
    }

    private static bool TryParseParameter(object? parameter, out bool expected)
    {
        switch (parameter)
        {
            case bool b:
                expected = b;
                return true;
            case string s when bool.TryParse(s, out var parsed):
                expected = parsed;
                return true;
            default:
                expected = false;
                return false;
        }
    }
}
