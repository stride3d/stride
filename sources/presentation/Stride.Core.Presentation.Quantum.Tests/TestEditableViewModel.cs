// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Core.Presentation.Dirtiables;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModels;

namespace Stride.Core.Presentation.Quantum.Tests;

public class TestEditableViewModel
{
    private sealed class Item(IViewModelServiceProvider serviceProvider) : EditableViewModel(serviceProvider)
    {
        private string? name;
        private string? status;

        public override IEnumerable<IDirtiable> Dirtiables => [];

        public string? Name { get => name; set => SetValue(ref name, value); }

        public string? Status { get => status; set => SetValueUncancellable(ref status, value); }
    }

    [Fact]
    public void AnUncancellableChangeNeedsNoUndoService()
    {
        // As a session that is destroyed: its services are gone, and a plugin that leaves it clears what it set there
        var undoRedo = new UndoRedoService(10);
        var services = new ViewModelServiceProvider([new NullDispatcherService(), undoRedo]);
        var item = new Item(services) { Status = "open" };
        services.UnregisterService(undoRedo);

        item.Status = null;

        Assert.Null(item.Status);
    }

    [Fact]
    public void AChangeCanBeUndoneAndAnUncancellableOneStays()
    {
        var undoRedo = new UndoRedoService(10);
        var item = new Item(new ViewModelServiceProvider([new NullDispatcherService(), undoRedo]));

        item.Name = "first";
        item.Status = "set";
        undoRedo.Undo();

        Assert.Null(item.Name);
        Assert.Equal("set", item.Status);
    }
}
