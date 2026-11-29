using DupRemover.Core;

namespace DupRemover.Core.Tests;

public class FolderTreeTests
{
    // D:\ -> Photos (2020, 2021), Docs
    private static readonly Dictionary<string, string[]> Fs = new(StringComparer.OrdinalIgnoreCase)
    {
        [@"D:\"] = ["Photos", "Docs"],
        [@"D:\Photos"] = ["2020", "2021"],
        [@"D:\Docs"] = [],
        [@"D:\Photos\2020"] = [],
        [@"D:\Photos\2021"] = [],
    };

    private static IReadOnlyList<ChildFolder> Loader(string path) =>
        Fs.TryGetValue(path, out var kids)
            ? kids.Select(k => new ChildFolder(Path.Combine(path, k), k)).ToList()
            : [];

    private static (FolderTree tree, FolderNode d) Build()
    {
        var tree = new FolderTree(Loader);
        var d = tree.AddRoot(new RootEntry(@"D:\", "D", NodeKind.FixedDrive));
        return (tree, d);
    }

    private static FolderNode Child(FolderNode n, string name)
    {
        n.EnsureChildrenLoaded();
        return n.Children.Single(c => c.Name == name);
    }

    [Fact]
    public void Checking_root_checks_subtree_and_makes_one_source()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        tree.Toggle(d);
        Assert.Equal(CheckState.Checked, photos.State);
        Assert.Equal(CheckState.Checked, Child(photos, "2020").State);   // loaded later: inherits
        var s = Assert.Single(tree.GetSources());
        Assert.Equal(@"D:\", s.Root);
        Assert.Empty(s.Exclusions);
    }

    [Fact]
    public void Unchecking_subfolder_makes_exclusion_and_partial_parent()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        var y2020 = Child(photos, "2020");
        tree.Toggle(d);
        tree.Toggle(y2020);
        Assert.Equal(CheckState.Indeterminate, photos.State);
        Assert.Equal(CheckState.Indeterminate, d.State);
        var s = Assert.Single(tree.GetSources());
        Assert.Equal([@"D:\Photos\2020"], s.Exclusions);
    }

    [Fact]
    public void Rechecking_inside_source_restores_instead_of_new_source()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        tree.Toggle(d);
        tree.Toggle(photos);
        tree.Toggle(photos);
        Assert.False(photos.IsSource);
        Assert.Equal(CheckState.Checked, d.State);
        var s = Assert.Single(tree.GetSources());
        Assert.Empty(s.Exclusions);
    }

    [Fact]
    public void Inner_checked_first_then_outer_gives_nested_sources()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        tree.Toggle(photos);
        tree.Toggle(d);
        Assert.True(photos.IsSource);
        Assert.True(d.IsSource);
        Assert.Equal([@"D:\", @"D:\Photos"], tree.GetSources().Select(s => s.Root));
    }

    [Fact]
    public void All_children_checked_shows_parent_checked_but_parent_is_not_a_source()
    {
        var (tree, d) = Build();
        tree.Toggle(Child(d, "Photos"));
        tree.Toggle(Child(d, "Docs"));
        Assert.Equal(CheckState.Checked, d.State);
        Assert.False(d.IsSource);
        Assert.Equal([@"D:\Docs", @"D:\Photos"], tree.GetSources().Select(s => s.Root).Order());
    }

    [Fact]
    public void Unchecking_outer_source_removes_nested_sources()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        tree.Toggle(photos);
        tree.Toggle(d);
        tree.Toggle(d);
        Assert.Empty(tree.GetSources());
        Assert.False(photos.IsSource);
    }

    [Fact]
    public void Same_folder_from_two_nodes_is_one_source()
    {
        var tree = new FolderTree(Loader);
        var pinned = tree.AddRoot(new RootEntry(@"D:\Photos", "Pictures", NodeKind.SpecialFolder));
        var d = tree.AddRoot(new RootEntry(@"D:\", "D", NodeKind.FixedDrive));
        var photos = Child(d, "Photos");
        tree.Toggle(pinned);
        tree.Toggle(photos);
        Assert.Equal([@"D:\Photos"], tree.GetSources().Select(s => s.Root));
    }

    /// <summary>Mimics a TwoWay x:Bind: every IsChecked change notification is written straight back.</summary>
    private static void EchoLikeBinding(FolderNode n)
    {
        n.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(FolderNode.IsChecked)) n.IsChecked = n.IsChecked; };
        foreach (var c in n.Children) EchoLikeBinding(c);
    }

    [Fact]
    public void Binding_write_back_does_not_retoggle_or_recurse()
    {
        // Regression: the setter used to treat every write as a click → endless toggling → stack overflow.
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        Child(photos, "2020");
        Child(d, "Docs");
        EchoLikeBinding(d);

        photos.IsChecked = true;                      // user click
        Assert.Equal(CheckState.Checked, photos.State);
        Assert.Equal(CheckState.Indeterminate, d.State);
        Assert.True(photos.IsSource);

        photos.IsChecked = photos.IsChecked;          // pure write-back: no change
        Assert.Equal(CheckState.Checked, photos.State);
    }

    [Fact]
    public void Clicking_indeterminate_checkbox_checks_it()
    {
        var (tree, d) = Build();
        var photos = Child(d, "Photos");
        tree.Toggle(photos);
        Assert.Equal(CheckState.Indeterminate, d.State);
        d.IsChecked = false;                          // what a two-state CheckBox writes when clicked from indeterminate
        Assert.Equal(CheckState.Checked, d.State);
        Assert.True(d.IsSource);
    }

    [Fact]
    public void Checkbox_write_toggles_and_raises_change()
    {
        var (tree, d) = Build();
        int raised = 0;
        tree.SelectionChanged += (_, _) => raised++;
        d.IsChecked = true;
        Assert.Equal(CheckState.Checked, d.State);
        d.IsChecked = false;
        Assert.Equal(CheckState.Unchecked, d.State);
        Assert.Equal(2, raised);
    }
}
