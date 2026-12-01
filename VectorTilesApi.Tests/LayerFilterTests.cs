// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Text.Json;
using OpenDataHubVectorTileApi.Models;
using OpenDataHubVectorTileApi.Services;
using Xunit;

namespace VectorTilesApi.Tests;

public class LayerFilterTests
{
    [Fact]
    public void DeclarationsMergeTheLayersOfOneName()
    {
        var (declared, error) = LayerFilterDeclarations.Parse("origin:enum,route:enum:shapes,route:enum:stops,active:bool,route2:enum:shapes,route2:enum");
        Assert.Null(error);
        Assert.NotNull(declared);
        Assert.Equal(new[] { "active", "origin", "route", "route2" }, declared.Select(d => d.Name));
        Assert.Null(declared[0].Layers);
        Assert.Equal("bool", declared[0].Type);
        Assert.Equal(new[] { "shapes", "stops" }, declared[2].Layers);
        Assert.Null(declared[3].Layers);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("origin:text")]
    [InlineData("origin:enum,")]
    [InlineData("or-igin:enum")]
    [InlineData("origin:enum:a.b")]
    [InlineData("origin:enum,origin:bool")]
    [InlineData("layer:enum")]
    public void MalformedDeclarationsAreRejected(string value)
    {
        var (declared, error) = LayerFilterDeclarations.Parse(value);
        Assert.Null(declared);
        Assert.NotNull(error);
    }

    [Fact]
    public void NoDeclarationIsAnEmptyList()
    {
        Assert.Empty(LayerFilterDeclarations.Parse(null).Declarations!);
        Assert.Empty(LayerFilterDeclarations.Parse("").Declarations!);
        Assert.Null(LayerFilterDeclarations.Parse(string.Join(',', Enumerable.Range(0, 33).Select(i => $"a{i % 4}:enum"))).Declarations);
        Assert.Null(LayerFilterDeclarations.Parse(string.Join(',', Enumerable.Range(0, 17).Select(i => $"a{i}:enum"))).Declarations);
    }

    [Fact]
    public void SummaryKeepsTheMostFrequentValuesAndCountsTheRestAsOther()
    {
        var counts = Enumerable.Range(0, 250).Select(i => new LayerFilterValue($"v{i:D3}", i < 10 ? 5 : 1));
        var summary = LayerFilterDeclarations.Summarize("origin", LayerFilterType.Enum, counts);
        Assert.Equal(LayerFilterDeclarations.MaxValues, summary.Values.Count);
        Assert.Equal("v000", summary.Values[0].Value);
        Assert.Equal(5, summary.Values[9].Count);
        Assert.Equal("v010", summary.Values[10].Value);
        Assert.Equal(50, summary.Other);
    }

    [Fact]
    public void BoolSummaryListsOnlyTrueAndFalse()
    {
        var summary = LayerFilterDeclarations.Summarize("active", LayerFilterType.Bool,
            [new("true", 3), new("false", 1), new("yes", 2), new("true", 1)]);
        Assert.Equal(new[] { ("true", 4L), ("false", 1L) }, summary.Values.Select(v => (v.Value, v.Count)));
        Assert.Equal(2, summary.Other);
    }

    [Fact]
    public void FilterSplitsClausesAndValuesAndUnescapes()
    {
        var (filter, error) = TileFilter.Parse(@"origin:B\:2|A22|A22;active:true;title:a\|b\;c\\d");
        Assert.Null(error);
        Assert.Equal(new[] { "active", "origin", "title" }, filter!.Clauses.Select(c => c.Name));
        Assert.Equal(new[] { "A22", "B:2" }, filter.Clauses[1].Values);
        Assert.Equal(new[] { @"a|b;c\d" }, filter.Clauses[2].Values);
    }

    [Fact]
    public void EqualFiltersHaveOneCanonicalText()
    {
        var first = TileFilter.Parse(@"origin:B\:2|A22;active:true").Filter!;
        var second = TileFilter.Parse(@"active:true;origin:A22|B\:2|A22").Filter!;
        Assert.Equal(@"active:true;origin:A22|B\:2", first.Canonical);
        Assert.Equal(first.Canonical, second.Canonical);
        Assert.Equal(first.Canonical, TileFilter.Parse(first.Canonical).Filter!.Canonical);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("origin:a:b")]
    [InlineData("origin:a;")]
    [InlineData("or-igin:a")]
    [InlineData(@"origin:a\b")]
    [InlineData(@"origin:a\")]
    [InlineData("origin:a;origin:b")]
    [InlineData("origin:a\u0000b")]
    [InlineData("origin:a\nb")]
    public void MalformedFiltersAreRejected(string value)
    {
        var (filter, error) = TileFilter.Parse(value);
        Assert.Null(filter);
        Assert.NotNull(error);
    }

    [Fact]
    public void FilterLimitsAndAbsence()
    {
        Assert.Null(TileFilter.Parse(null).Filter);
        Assert.Null(TileFilter.Parse("").Error);
        Assert.NotNull(TileFilter.Parse("a:" + string.Join('|', Enumerable.Range(0, 101))).Error);
        Assert.NotNull(TileFilter.Parse(string.Join(';', Enumerable.Range(0, 17).Select(i => $"a{i}:x"))).Error);
        Assert.NotNull(TileFilter.Parse("a:" + new string('x', TileFilter.MaxLength)).Error);
        Assert.Null(LayerFilterDeclarations.Parse(string.Join(',', Enumerable.Range(0, 32).Select(i => new string('n', 60) + $"{i % 16:D2}:enum:" + new string('l', 64)))).Declarations);
    }

    [Fact]
    public void FilterTypesDeclareTheirValuesAndMerge()
    {
        Assert.Equal(["bool", "enum", "set"], LayerFilterType.All.Select(t => t.Name));
        Assert.Same(LayerFilterType.Bool, LayerFilterType.Find("bool"));
        Assert.Null(LayerFilterType.Find("range"));
        Assert.True(LayerFilterType.Bool.Accepts("true"));
        Assert.False(LayerFilterType.Bool.Accepts("yes"));
        Assert.True(LayerFilterType.Enum.Accepts("yes"));
        Assert.Equal(LayerFilterType.Bool, LayerFilterType.Merge([LayerFilterType.Bool, LayerFilterType.Bool]));
        Assert.Equal(LayerFilterType.Enum, LayerFilterType.Merge([LayerFilterType.Bool, LayerFilterType.Enum]));
        Assert.True(LayerFilterType.Set.Accepts("hiking"));
        Assert.Equal(LayerFilterType.Set, LayerFilterType.Merge([LayerFilterType.Set, LayerFilterType.Set]));
        Assert.Null(LayerFilterType.Merge([LayerFilterType.Set, LayerFilterType.Enum]));
        Assert.Null(LayerFilterType.Merge([LayerFilterType.Bool, LayerFilterType.Set, LayerFilterType.Enum]));
    }

    [Theory]
    [InlineData("""["hiking","cycling"]""", null)]
    [InlineData("[]", null)]
    [InlineData("null", null)]
    [InlineData("\"hiking\"", "is not an array of strings")]
    [InlineData("""["hiking",3]""", "is not an array of strings")]
    [InlineData("""["a","b","c"]""", "has 3 elements, at most 2")]
    [InlineData("""["abcdefgh"]""", "has an element longer than 7 characters")]
    [InlineData("""["a","b","a"]""", "has 3 elements, at most 2")]
    [InlineData("""["a","a"]""", "holds the element \"a\" twice")]
    public void ASetPropertyIsAnArrayOfStringsWithinTheLimits(string value, string? problem)
    {
        using var property = JsonDocument.Parse(value);
        Assert.Equal(problem, LayerFilterType.Set.Check(property.RootElement, new LayerFilterLimits(2, 7)));
    }

    [Fact]
    public void ScalarTypesTakeAnyPropertyAsBefore()
    {
        using var property = JsonDocument.Parse("""["a","b","c"]""");
        Assert.Null(LayerFilterType.Enum.Check(property.RootElement, new LayerFilterLimits(1, 1)));
        Assert.Null(LayerFilterType.Bool.Check(property.RootElement, new LayerFilterLimits(1, 1)));
    }

    [Fact]
    public void AFeatureIsCheckedAgainstTheDeclarationsOfItsLayer()
    {
        var (declared, _) = LayerFilterDeclarations.Parse("tags:set:points,origin:enum");
        using var props = JsonDocument.Parse("""{"tags":"hiking","origin":["a"]}""");
        var limits = LayerFilterLimits.Default;

        Assert.Equal("tags, declared set, is not an array of strings",
            LayerFilterDeclarations.Check(declared!, "points", props.RootElement, limits));
        Assert.Null(LayerFilterDeclarations.Check(declared!, "tracks", props.RootElement, limits));
        using var missing = JsonDocument.Parse("""{"origin":"a"}""");
        Assert.Null(LayerFilterDeclarations.Check(declared!, "points", missing.RootElement, limits));
    }

    [Fact]
    public void ADeclaredTypeOutsideTheRegistryIsRejected()
    {
        var (declarations, error) = LayerFilterDeclarations.Parse("active:range");
        Assert.Null(declarations);
        Assert.Contains("bool|enum", error);
    }

    [Fact]
    public void MergedSummariesAddUpAndListOnlyWhatTheMergedTypeAccepts()
    {
        var merged = LayerFilterDeclarations.Merge(
        [
            new LayerFilterSummary("active", "bool", [new("true", 3), new("false", 1)], 0),
            new LayerFilterSummary("active", "enum", [new("true", 2), new("maybe", 5)], 1),
            new LayerFilterSummary("lit", "bool", [new("true", 1)], 0),
            new LayerFilterSummary("lit", "bool", [new("false", 2)], 0),
            new LayerFilterSummary("mixed", "set", [new("a", 2)], 0),
            new LayerFilterSummary("mixed", "enum", [new("a", 1)], 0),
            new LayerFilterSummary("tags", "set", [new("hiking", 2), new("cycling", 1)], 0),
            new LayerFilterSummary("tags", "set", [new("hiking", 1)], 3)
        ]);

        var active = merged.Filters[0];
        Assert.Equal(("active", "enum", 1L), (active.Name, active.Type, active.Other));
        Assert.Equal([new LayerFilterValue("maybe", 5), new("true", 5), new("false", 1)], active.Values);
        Assert.Equal(("lit", "bool"), (merged.Filters[1].Name, merged.Filters[1].Type));
        Assert.Equal([new LayerFilterValue("false", 2), new("true", 1)], merged.Filters[1].Values);
        Assert.Equal(new[] { "active", "lit", "tags" }, merged.Filters.Select(f => f.Name));
        Assert.Equal(("set", 3L), (merged.Filters[2].Type, merged.Filters[2].Other));
        Assert.Equal([new LayerFilterValue("hiking", 3), new("cycling", 1)], merged.Filters[2].Values);
    }
}
