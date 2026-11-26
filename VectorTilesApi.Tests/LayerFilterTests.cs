// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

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
        var summary = LayerFilterDeclarations.Summarize("origin", "enum", counts);
        Assert.Equal(LayerFilterDeclarations.MaxValues, summary.Values.Count);
        Assert.Equal("v000", summary.Values[0].Value);
        Assert.Equal(5, summary.Values[9].Count);
        Assert.Equal("v010", summary.Values[10].Value);
        Assert.Equal(50, summary.Other);
    }

    [Fact]
    public void BoolSummaryListsOnlyTrueAndFalse()
    {
        var summary = LayerFilterDeclarations.Summarize("active", "bool",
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
    public void QueryFiltersTheLayerSourceBeforeClustering()
    {
        foreach (var query in new[]
        {
            VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12, null, 2),
            VectorTileService.CreateLayersTileQuery(null, AllowedOperationMode.points, true, 12, null, 2)
        })
        {
            var source = query[..query.IndexOf("), bounds AS (", StringComparison.Ordinal)];
            Assert.Contains("(f.props ->> @filter_name_0) = ANY(@filter_values_0)", source);
            Assert.Contains("<> ALL(@filter_scope_1)", source);
            Assert.DoesNotContain("@filter_name_2", query);
        }
        Assert.DoesNotContain("@filter_", VectorTileService.CreateLayerTileQuery(null, AllowedOperationMode.points, true, 12));
    }
}
