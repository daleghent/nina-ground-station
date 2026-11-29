using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DaleGhent.NINA.GroundStation.Config;
using DaleGhent.NINA.GroundStation.Images;
using DaleGhent.NINA.GroundStation.Slack;
using NINA.Image.ImageData;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NSubstitute;
using NUnit.Framework;
using SlackNet;
using SlackNet.WebApi;
using ImageData = DaleGhent.NINA.GroundStation.Images.ImageData;
using Plugin = DaleGhent.NINA.GroundStation.GroundStation;
using SlackClient = DaleGhent.NINA.GroundStation.Slack.SlackClient;

namespace GroundStation.Tests;

[NonParallelizable]
public abstract class ProfileTestBase {
    protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    protected GroundStationConfig config;
    private GroundStationConfig originalConfig;
    protected IProfileService profiles;

    [SetUp]
    public void SetUp() {
        profiles = Substitute.For<IProfileService>();
        var settings = new PluginSettings();
        profiles.ActiveProfile.PluginSettings.Returns(settings);
        settings.SetValue(PluginOptionsAccessor.GetAssemblyGuid(typeof(Plugin)).Value, "GroundStationProfileMigrated", true);
        config = new GroundStationConfig(profiles);
        originalConfig = Plugin.GroundStationConfig;
        typeof(Plugin).GetProperty(nameof(Plugin.GroundStationConfig)).SetValue(null, config);
    }

    [TearDown]
    public void RestoreProfile() {
        config.Dispose();
        typeof(Plugin).GetProperty(nameof(Plugin.GroundStationConfig)).SetValue(null, originalConfig);
    }
}

public partial class ImageDeliveryTests : ProfileTestBase {
    private ImageService service;

    [TearDown]
    public async Task StopService() {
        if (service != null) await service.StopAsync().WaitAsync(Timeout);
        service = null;
    }

    private static ImageSavedEventArgs Frame(string name, string type = "LIGHT", string target = "A") {
        var result = new ImageSavedEventArgs {
            MetaData = new ImageMetaData(), PathToImage = new Uri(Path.GetFullPath(name + ".fits")),
            StarDetectionAnalysis = new StarDetectionAnalysis { DetectedStars = 7 },
        };
        result.MetaData.Image.ImageType = type;
        result.MetaData.Target.Name = target;
        return result;
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ImageService CreateService(ImageRenderer render, ImagePublisher discord, ImagePublisher slack, ImagePublisher mqtt) =>
        new(profiles, _ => render, () => discord, () => slack, () => mqtt);

    [Test]
    public async Task ProfileChangeDuringAdmissionDiscardsBothPartialDeliveries() {
        config.DiscordImageEventEnabled = true;
        config.MqttImagePubliserEnabled = config.MqttImagePubliserMetadataOnly = true;
        var other = Substitute.For<IProfile>();
        other.PluginSettings.Returns(new PluginSettings());
        var deliveries = new ConcurrentQueue<string>();
        var imageDone = Signal();
        var metadataDone = Signal();
        ImagePublisher Record(TaskCompletionSource done) => (frame, _, _) => {
            deliveries.Enqueue(Path.GetFileNameWithoutExtension(frame.ImagePath));
            done.TrySetResult();
            return Task.CompletedTask;
        };
        service = new ImageService(profiles, _ => (_, _) => Task.FromResult(new EncodedImage([1], "image/png", "png")),
            () => {
                profiles.ActiveProfile.Returns(other);
                return Record(imageDone);
            }, () => throw new AssertionException("Slack disabled"), () => Record(metadataDone));
        service.Enqueue(Frame("mixed-settings"));
        config.DiscordImageEventEnabled = true;
        config.MqttImagePubliserEnabled = config.MqttImagePubliserMetadataOnly = true;
        service.Enqueue(Frame("new-profile"));
        await Task.WhenAll(imageDone.Task, metadataDone.Task).WaitAsync(Timeout);
        Assert.That(deliveries, Is.EqualTo(new[] { "new-profile", "new-profile" }));
    }

    [Test]
    public async Task FirstAndEveryNthAreSelectedPerTypeAndTargetBeforeRendering() {
        config.DiscordImageEventEnabled = config.SlackImageEventEnabled = true;
        config.SlackOAuthToken = "test-only";
        config.DiscordImageInterval = 3;
        config.SlackImageInterval = 2;
        config.DiscordImageTypesSelected = "LIGHT,FLAT";
        config.SlackImageTypesSelected = "LIGHT,DARK";
        config.MqttImagePubliserEnabled = true;
        config.MqttImageTypesSelected = "BIAS";
        var renders = new List<string>();
        var discord = new List<string>();
        var slack = new List<string>();
        var last = Signal();
        static string Name(ImageData data) => Path.GetFileNameWithoutExtension(data.ImagePath);
        service = CreateService(
            (data, _) => {
                renders.Add(Name(data));
                return Task.FromResult(new EncodedImage([1], "image/png", "png"));
            },
            (data, _, _) => { discord.Add(Name(data)); return Task.CompletedTask; },
            (data, _, _) => { slack.Add(Name(data)); return Task.CompletedTask; },
            (_, _, _) => { last.SetResult(); return Task.CompletedTask; });

        for (int i = 1; i <= 6; i++) service.Enqueue(Frame("light" + i));
        service.Enqueue(Frame("flat", "FLAT"));
        service.Enqueue(Frame("otherTarget", target: "B"));
        service.Enqueue(Frame("dark", "DARK"));
        service.Enqueue(Frame("excluded", "SNAPSHOT"));
        service.Enqueue(Frame("last", "BIAS"));
        await last.Task.WaitAsync(Timeout);
        Assert.That(discord, Is.EqualTo(new[] { "light1", "light3", "light6", "flat", "otherTarget" }));
        Assert.That(slack, Is.EqualTo(new[] { "light1", "light2", "light4", "light6", "otherTarget", "dark" }));
        Assert.That(renders, Is.EqualTo(new[] { "light1", "light2", "light3", "light4", "light6", "flat", "otherTarget", "dark", "last" }));
    }

    [Test]
    public async Task MetadataOnlyPublishesDuringBlockedRenderAndSurvivesRenderFailure() {
        config.MqttImagePubliserEnabled = config.MqttImagePubliserMetadataOnly = true;
        config.MqttImageTypesSelected = "LIGHT,BIAS";
        config.DiscordImageEventEnabled = true;
        config.DiscordImageTypesSelected = "LIGHT";
        var entered = Signal();
        var release = Signal();
        var metadataDone = Signal();
        var nextImage = Signal();
        var metadata = new ConcurrentQueue<string>();
        int renders = 0;
        service = CreateService(async (_, token) => {
            if (Interlocked.Increment(ref renders) == 1) {
                entered.SetResult();
                await release.Task.WaitAsync(token);
                throw new IOException("Simulated unreadable FITS");
            }
            return new EncodedImage([1], "image/png", "png");
        }, (_, _, _) => { nextImage.SetResult(); return Task.CompletedTask; },
        (_, _, _) => throw new AssertionException("Unexpected Slack delivery"),
        (frame, image, _) => {
            Assert.That(image, Is.Null);
            metadata.Enqueue(Path.GetFileNameWithoutExtension(frame.ImagePath));
            if (metadata.Count == 2) metadataDone.SetResult();
            return Task.CompletedTask;
        });
        service.Enqueue(Frame("mixed"));
        await entered.Task.WaitAsync(Timeout);
        service.Enqueue(Frame("excluded", "DARK"));
        service.Enqueue(Frame("metadataOnly", "BIAS"));
        await metadataDone.Task.WaitAsync(Timeout);
        Assert.That(metadata.ToArray(), Is.EqualTo(new[] { "mixed", "metadataOnly" }));
        Assert.That(renders, Is.EqualTo(1));
        release.SetResult();
        service.Enqueue(Frame("next"));
        await nextImage.Task.WaitAsync(Timeout);
        Assert.That(renders, Is.EqualTo(2));
    }

    [Test]
    public async Task LastUploadReleasesSharedBufferWhileSlackChatIsStillPending() {
        config.DiscordImageEventEnabled = config.SlackImageEventEnabled = true;
        config.SlackOAuthToken = "test-only";
        var discordReading = Signal();
        var discordFinished = Signal();
        var slackReading = Signal();
        var slackChat = Signal();
        var finishChat = Signal();
        var nextRender = Signal();
        var slackUpload = new TaskCompletionSource<ExternalFileReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        // This transport deliberately keeps no call history or stream reference.
        var files = DispatchProxy.Create<IFilesApi, UploadTransport>();
        ((UploadTransport)files).Upload = () => {
            slackReading.TrySetResult();
            return slackUpload.Task;
        };
        var chat = Substitute.For<IChatApi>();
        var api = Substitute.For<ISlackApiClient>();
        api.Files.Returns(files);
        api.Chat.Returns(chat);
        chat.PostMessage(Arg.Any<Message>(), Arg.Any<CancellationToken>()).Returns(async call => {
            slackChat.TrySetResult();
            await finishChat.Task.WaitAsync(call.Arg<CancellationToken>());
            return new PostMessageResponse();
        });
        var client = new SlackClient(api);
        int renders = 0;
        WeakReference bytes = null;
        bool shared = false;
        service = CreateService((_, _) => {
            if (Interlocked.Increment(ref renders) > 1) nextRender.TrySetResult();
            var image = new EncodedImage(new byte[4 * 1024 * 1024], "image/png", "png");
            bytes = new WeakReference(image.Bytes);
            return Task.FromResult(image);
        }, async (_, image, token) => {
            discordReading.TrySetResult();
            await discordFinished.Task.WaitAsync(token);
            GC.KeepAlive(image.Bytes);
        }, (_, image, token) => {
            shared = ReferenceEquals(bytes.Target, image.Bytes);
            return client.PostImage(new SlackImage {
                FileName = "frame.png", Channel = new() { Id = "test" }, Title = "frame", BodyText = "test",
            }, image.Bytes, token);
        }, (_, _, _) => throw new AssertionException("Unexpected MQTT delivery"));

        var saved = EnqueueWithDisplayBitmap(service);
        await Task.WhenAll(discordReading.Task, slackReading.Task).WaitAsync(Timeout);
        service.Enqueue(Frame("next"));
        Collect();
        Assert.That(shared, Is.True);
        Assert.That(saved.Event.IsAlive || saved.DisplayBitmap.IsAlive, Is.False);
        Assert.That(bytes.IsAlive, Is.True);
        discordFinished.SetResult();
        Collect();
        Assert.That(bytes.IsAlive, Is.True, "Slack still needs the bytes");
        slackUpload.SetResult(new ExternalFileReference { Id = "uploaded" });
        await slackChat.Task.WaitAsync(Timeout);
        Assert.That(renders, Is.EqualTo(1), "no second render while delivery is pending");
        await AssertCollected(bytes, "only Slack's file ID is needed during chat");
        finishChat.SetResult();
        await nextRender.Task.WaitAsync(Timeout);
    }

    public class UploadTransport : DispatchProxy {
        public Func<Task<ExternalFileReference>> Upload { get; set; }

        protected override object Invoke(MethodInfo method, object[] args) =>
            method.Name == nameof(IFilesApi.Upload) && args[0] is FileUpload
                ? Upload()
                : throw new NotSupportedException(method.Name);
    }

    [Test]
    public async Task ShutdownWaitsForActiveReaderAndDiscardsPendingFrames() {
        config.DiscordImageEventEnabled = true;
        var reading = Signal();
        var cancelling = Signal();
        var acknowledge = Signal();
        WeakReference bytes = null;
        int renders = 0;
        service = CreateService((_, _) => {
            renders++;
            var image = new EncodedImage(new byte[1024 * 1024], "image/png", "png");
            bytes = new WeakReference(image.Bytes);
            return Task.FromResult(image);
        }, async (_, image, token) => {
            using var registration = token.Register(() => cancelling.TrySetResult());
            reading.SetResult();
            await acknowledge.Task;
            GC.KeepAlive(image.Bytes);
            token.ThrowIfCancellationRequested();
        }, (_, _, _) => Task.CompletedTask, (_, _, _) => Task.CompletedTask);

        service.Enqueue(Frame("active"));
        service.Enqueue(Frame("pending"));
        await reading.Task.WaitAsync(Timeout);
        var shutdown = service.StopAsync();
        service = null;
        try {
            await cancelling.Task.WaitAsync(Timeout);
            Collect();
            Assert.That(shutdown.IsCompleted, Is.False);
            Assert.That(bytes.IsAlive, Is.True);
        } finally {
            acknowledge.SetResult();
            await shutdown.WaitAsync(Timeout);
        }
        await AssertCollected(bytes, "the cancelled reader finished");
        Assert.That(renders, Is.EqualTo(1));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Event, WeakReference DisplayBitmap) EnqueueWithDisplayBitmap(ImageService service) {
        var saved = Frame("sample");
        saved.Image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Gray8, null, new byte[16], 4);
        saved.Image.Freeze();
        service.Enqueue(saved);
        return (new WeakReference(saved), new WeakReference(saved.Image));
    }

    private static void Collect() {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static async Task AssertCollected(WeakReference reference, string reason) {
        // Task continuations may run inline on the publisher's completion stack.
        // Let that stack unwind before checking for a persistent owner.
        for (int attempt = 0; attempt < 20 && reference.IsAlive; attempt++) {
            await Task.Delay(20);
            Collect();
        }
        Assert.That(reference.IsAlive, Is.False, reason);
    }
}
