using System.Text.Json;
using System.Text.Json.Nodes;
using Sanare.Core.Extraction;
using Sanare.Sample;

namespace Sanare.Core.Tests.Unit.Samples;

public class TabletVendorTests
{
    public static TheoryData<string> VendorKeys => [.. TabletVendor.All.Select(vendor => vendor.Key)];

    [Fact]
    public void All_CoversLenovoAndHonor() =>
        Assert.Equal(["lenovo", "honor"], TabletVendor.All.Select(vendor => vendor.Key));

    [Theory]
    [InlineData("Honor")]
    [InlineData("LENOVO")]
    public void Find_IgnoresCase(string key) =>
        Assert.Equal(key, TabletVendor.Find(key).Key, ignoreCase: true);

    [Fact]
    public void Find_RejectsAnUnknownVendor() =>
        Assert.Contains("lenovo, honor", Assert.Throws<ArgumentException>(() => TabletVendor.Find("acme")).Message);

    [Theory]
    [MemberData(nameof(VendorKeys))]
    public void Schemas_DifferFromTheSharedTypesOnlyInTheRootDescription(string key)
    {
        var vendor = TabletVendor.Find(key);

        Assert.Equal(WithoutRootDescription(SchemaJson.Create<TabletListing>()), WithoutRootDescription(vendor.ListingSchema()));
        Assert.Equal(WithoutRootDescription(SchemaJson.Create<TabletDetail>()), WithoutRootDescription(vendor.DetailSchema()));
    }

    [Theory]
    [MemberData(nameof(VendorKeys))]
    public void Schemas_AppendTheVendorsOwnInstructions(string key)
    {
        var vendor = TabletVendor.Find(key);

        var listing = RootDescription(vendor.ListingSchema());
        Assert.StartsWith(RootDescription(SchemaJson.Create<TabletListing>()), listing, StringComparison.Ordinal);
        Assert.Contains(vendor.AcceptLanguage, listing, StringComparison.Ordinal);
        Assert.Contains(vendor.ListerNotes, listing, StringComparison.Ordinal);

        var detail = RootDescription(vendor.DetailSchema());
        Assert.StartsWith(RootDescription(SchemaJson.Create<TabletDetail>()), detail, StringComparison.Ordinal);
        Assert.Contains(vendor.AcceptLanguage, detail, StringComparison.Ordinal);
        Assert.Contains(vendor.DetailNotes, detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Schemas_GiveEachVendorItsOwnInstructions()
    {
        var lenovo = TabletVendor.Find("lenovo");
        var honor = TabletVendor.Find("honor");

        Assert.Contains("Meer resultaten laden", lenovo.ListingSchema().GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Meer resultaten laden", honor.ListingSchema().GetRawText(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Lenovo")]
    [InlineData("Honor")]
    [InlineData("nl-NL")]
    [InlineData("Meer resultaten laden")]
    [InlineData("ZAEH0167SE")]
    public void SharedTypes_NameNoVendor(string vendorSpecific)
    {
        Assert.DoesNotContain(vendorSpecific, SchemaJson.Create<TabletListing>().GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(vendorSpecific, SchemaJson.Create<TabletDetail>().GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    private static string RootDescription(JsonElement schema) => schema.GetProperty("description").GetString()!;

    private static string WithoutRootDescription(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        node.Remove("description");
        return node.ToJsonString();
    }
}
