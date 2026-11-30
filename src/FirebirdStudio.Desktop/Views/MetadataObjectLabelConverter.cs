using Avalonia.Data.Converters;
using FirebirdStudio.Core.Database;
using FirebirdStudio.Desktop.Services;

namespace FirebirdStudio.Desktop.Views;

public sealed class MetadataObjectLabelConverter : FuncValueConverter<DatabaseMetadataObject, string?>
{
    public MetadataObjectLabelConverter() : base(item =>
    {
        if (item?.Kind != "Category")
            return item?.Name;

        var category = StudioText.MetadataCategoryName(item.Name);
        return item.TotalObjectCount is { } count
            ? $"{category} ({count.ToString("N0", StudioText.Culture)})"
            : category;
    })
    { }
}
