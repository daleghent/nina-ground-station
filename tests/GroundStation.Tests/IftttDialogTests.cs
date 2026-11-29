using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DaleGhent.NINA.GroundStation.SendToIftttWebhook;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NINA.Core.Utility.WindowService;
using NSubstitute;
using NUnit.Framework;

namespace GroundStation.Tests;

public class IftttDialogTests {
    [Test, Apartment(ApartmentState.STA)]
    public async Task ConfigureEditsAndRestoresThreeIndependentValues() {
        var instruction = new SendToIftttWebhook { EventName = "capture", Value1 = "original" };
        var window = Substitute.For<IWindowService>();
        instruction.WindowService = window;
        var dialog = Substitute.For<IDispatcherOperationWrapper>();
        dialog.GetAwaiter().Returns(Task.CompletedTask.GetAwaiter());
        string[] entered = ["one", "two", "three"];
        string[] expected = ["original", "", ""];
        window.ShowDialog(default).ReturnsForAnyArgs(call => {
            var view = new SendToIftttWebhookSetupView { DataContext = call.Arg<SendToIftttWebhookSetup>() };
            view.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            var fields = LogicalTreeHelper.GetChildren((DependencyObject)view.Content).OfType<Grid>().Single();
            for (var i = 0; i < entered.Length; i++) {
                var row = fields.Children.OfType<FrameworkElement>().Where(e => Grid.GetRow(e) == i + 2).ToArray();
                Assert.That(row.OfType<Label>().Single().Content, Is.EqualTo($"Value {i + 1}"));
                var editor = row.Single(e => Grid.GetColumn(e) == 1);
                var property = DependencyPropertyDescriptor.FromName("Text", editor.GetType(), editor.GetType()).DependencyProperty;
                var binding = editor.GetBindingExpression(property);
                binding.UpdateTarget();
                Assert.That(editor.GetValue(property), Is.EqualTo(expected[i]));
                editor.SetCurrentValue(property, entered[i]);
                binding.UpdateSource();
            }
            return dialog;
        });
        await instruction.OpenConfigurationWindowCommand.ExecuteAsync(null);
        var saved = JObject.FromObject(instruction);
        Assert.That(Enumerable.Range(1, 3).Select(i => (string)saved[$"Value{i}"]), Is.EqualTo(entered));
        var reopened = new SendToIftttWebhook();
        JsonConvert.PopulateObject(saved.ToString(), reopened);
        expected = entered;
        reopened.WindowService = window;
        await reopened.OpenConfigurationWindowCommand.ExecuteAsync(null);
    }
}
