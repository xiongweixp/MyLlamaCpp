using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;

namespace llamapanel;

public sealed class LoadingVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
    {
        bool loading = value is true;
        if (parameter as string == "inverse") loading = !loading;
        return loading ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
