using System.Globalization;
using System.Windows.Controls;
using System.Windows.Data;

namespace CDir.Controls;

public sealed class FileRowNumberConverter : IMultiValueConverter
{
    public object Convert(object[] Values, Type TargetType, object Parameter, CultureInfo Culture)
    {
        var Index = Values[0] is DataGridRow Row ? Row.GetIndex() : -1;
        return Index >= 0 ? (Index + 1).ToString(Culture) : "";
    }

    public object[] ConvertBack(object Value, Type[] TargetTypes, object Parameter, CultureInfo Culture) =>
        throw new NotSupportedException();
}
