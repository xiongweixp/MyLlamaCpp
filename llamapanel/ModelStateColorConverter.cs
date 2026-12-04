using System;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace llamapanel;

public sealed class ModelStateColorConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        var color = (value as string) switch
        {
            "已加载" or "休眠中" => Color.FromArgb(255, 194, 88, 46),
            "未加载" or "加载失败" => Color.FromArgb(255, 19, 133, 100),
            "加载中" => Color.FromArgb(255, 39, 113, 185),
            "卸载中" => Color.FromArgb(255, 194, 88, 46),
            _ => Color.FromArgb(255, 128, 128, 128)
        };
        return new SolidColorBrush(color);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
