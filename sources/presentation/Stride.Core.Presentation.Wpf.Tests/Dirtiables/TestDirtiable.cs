// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net) and Silicon Studio Corp. (https://www.siliconstudio.co.jp)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using Xunit;
using Stride.Core.Transactions;
using Stride.Core.Presentation.Dirtiables;

namespace Stride.Core.Presentation.Tests.Dirtiables
{
    public class TestDirtiable
    {
        [Fact]
        public void TestDoAction()
        {
            var stack = new TransactionStack(5);
            using (new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                using (stack.CreateTransaction())
                {
                    var operation = new SimpleDirtyingOperation(dirtiable.Yield());
                    stack.PushOperation(operation);
                }
                Assert.True(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestDoAndSave()
        {
            var stack = new TransactionStack(5);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                var operation = new SimpleDirtyingOperation(dirtiable.Yield());
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(operation);
                }
                Assert.True(dirtiable.IsDirty);
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestUndo()
        {
            var stack = new TransactionStack(5);
            using (new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                var operation = new SimpleDirtyingOperation(dirtiable.Yield());
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(operation);
                }
                Assert.True(dirtiable.IsDirty);
                stack.Rollback();
                Assert.False(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestRedo()
        {
            var stack = new TransactionStack(5);
            using (new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                var operation = new SimpleDirtyingOperation(dirtiable.Yield());
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(operation);
                }
                Assert.True(dirtiable.IsDirty);
                stack.Rollback();
                stack.Rollforward();
                Assert.True(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestSaveUndoSaveRedo()
        {
            var stack = new TransactionStack(5);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                var operation = new SimpleDirtyingOperation(dirtiable.Yield());
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(operation);
                }
                Assert.True(dirtiable.IsDirty);
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
                stack.Rollback();
                Assert.True(dirtiable.IsDirty);
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
                stack.Rollforward();
                Assert.True(dirtiable.IsDirty);
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestDirtiableSnapshotUndoRedo()
        {
            var stack = new TransactionStack(5);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                var otherDirtiable = new SimpleDirtiable();
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation([dirtiable, otherDirtiable]));
                }
                Assert.True(dirtiable.IsDirty);
                Assert.True(otherDirtiable.IsDirty);
                manager.CreateSnapshot(dirtiable);
                Assert.False(dirtiable.IsDirty);
                Assert.True(otherDirtiable.IsDirty);
                stack.Rollback();
                Assert.True(dirtiable.IsDirty);
                Assert.False(otherDirtiable.IsDirty);
                stack.Rollforward();
                Assert.False(dirtiable.IsDirty);
                Assert.True(otherDirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestSaveAfterDirtiableSnapshot()
        {
            var stack = new TransactionStack(5);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                }
                manager.CreateSnapshot(dirtiable);
                stack.Rollback();
                Assert.True(dirtiable.IsDirty);
                // A snapshot of the whole stack replaces the snapshot of the dirtiable
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
                stack.Rollforward();
                Assert.True(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestUndoSavedOperationThenDropItsRedo()
        {
            var stack = new TransactionStack(5);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                }
                manager.CreateSnapshot();
                stack.Rollback();
                // A new transaction drops the redo of the saved operation, which can't be done again
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                }
                stack.Rollback();
                Assert.True(dirtiable.IsDirty);
                manager.CreateSnapshot();
                Assert.False(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestDiscardSavedOperationWhenStackIsFull()
        {
            var stack = new TransactionStack(1);
            using (var manager = new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                }
                manager.CreateSnapshot();
                // The stack is full: this transaction discards the saved one, which stays done
                using (stack.CreateTransaction())
                {
                    stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                }
                Assert.True(dirtiable.IsDirty);
                stack.Rollback();
                Assert.False(dirtiable.IsDirty);
            }
        }

        [Fact]
        public void TestDiscardUnsavedOperationWhenStackIsFull()
        {
            var stack = new TransactionStack(1);
            using (new DirtiableManager(stack))
            {
                var dirtiable = new SimpleDirtiable();
                for (var i = 0; i < 2; ++i)
                {
                    using (stack.CreateTransaction())
                    {
                        stack.PushOperation(new SimpleDirtyingOperation(dirtiable.Yield()));
                    }
                }
                stack.Rollback();
                Assert.True(dirtiable.IsDirty);
            }
        }
    }
}
