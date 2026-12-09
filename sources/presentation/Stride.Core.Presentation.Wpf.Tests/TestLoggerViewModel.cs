// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Stride.Core.Diagnostics;
using Stride.Core.Presentation.Services;
using Stride.Core.Presentation.ViewModel;
using Stride.Core.Presentation.ViewModels;
using Xunit;

namespace Stride.Core.Presentation.Tests
{
    /// <summary>
    /// The messages <see cref="LoggerViewModel"/> keeps past <see cref="LoggerViewModel.MaximumMessages"/>.
    /// </summary>
    public class TestLoggerViewModel
    {
        private const string Notice = "Older messages were removed.";

        private static (LoggerViewModel ViewModel, LoggerResult Logger, List<NotifyCollectionChangedAction> Actions) Create(int maximum)
        {
            var logger = new LoggerResult();
            logger.ActivateLog(LogMessageType.Debug);
            // The messages arrive at once: no dispatcher thread, no delay
            var viewModel = new LoggerViewModel(new ViewModelServiceProvider([new NullDispatcherService()]), logger)
            {
                UpdateInterval = -1,
                MaximumMessages = maximum,
                MaximumMessagesNotice = Notice,
            };
            var actions = new List<NotifyCollectionChangedAction>();
            viewModel.Messages.CollectionChanged += (_, e) => actions.Add(e.Action);
            return (viewModel, logger, actions);
        }

        [Fact]
        public void TheErrorsStayWhileOlderDetailsCanGo()
        {
            var (viewModel, logger, actions) = Create(10);

            logger.Error("the code doesn't build");
            for (var i = 0; i < 30; i++)
                logger.Verbose($"detail {i}");
            logger.Info("summary");

            var texts = viewModel.Messages.Select(x => x.Text).ToList();
            Assert.Equal(Notice, texts[0]);
            Assert.Equal("the code doesn't build", texts[1]);
            Assert.Equal("summary", texts[^1]);
            // The newest details stay, the oldest go
            Assert.Contains("detail 29", texts);
            Assert.DoesNotContain("detail 0", texts);
            Assert.InRange(viewModel.Messages.Count, 2, 10 + 1 + 10 / 10);
            // A trim is one reset, not one removal for each message
            Assert.DoesNotContain(NotifyCollectionChangedAction.Remove, actions);
        }

        [Fact]
        public void TheInfoGoesBeforeTheWarnings()
        {
            var (viewModel, logger, _) = Create(10);

            logger.Warning("first warning");
            for (var i = 0; i < 20; i++)
                logger.Info($"info {i}");

            var texts = viewModel.Messages.Select(x => x.Text).ToList();
            Assert.Equal("first warning", texts[1]);
            Assert.Contains("info 19", texts);
            Assert.DoesNotContain("info 0", texts);
        }

        [Fact]
        public void OnlyWarningsAndErrorsLeftGoOldestFirst()
        {
            var (viewModel, logger, _) = Create(10);

            for (var i = 0; i < 20; i++)
                logger.Warning($"warning {i}");

            var texts = viewModel.Messages.Select(x => x.Text).ToList();
            Assert.Equal(Notice, texts[0]);
            Assert.Contains("warning 19", texts);
            Assert.DoesNotContain("warning 0", texts);
            Assert.InRange(viewModel.Messages.Count, 2, 10 + 1 + 10 / 10);
        }
    }
}
