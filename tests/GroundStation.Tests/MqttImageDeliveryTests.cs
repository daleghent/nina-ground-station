using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DaleGhent.NINA.GroundStation.Images;
using MQTTnet;
using MQTTnet.Server;
using Newtonsoft.Json.Linq;
using NINA.Core.Enum;
using NINA.Image.Interfaces;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using NSubstitute;
using NUnit.Framework;

namespace GroundStation.Tests;

public partial class ImageDeliveryTests {
    [TestCase(ImageFormatEnum.PNG, false)]
    [TestCase(ImageFormatEnum.JPEG, true)]
    public async Task SavedEventPublishesMetadataAndEncodedImageToLocalBroker(ImageFormatEnum format, bool retain) {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var messages = Channel.CreateUnbounded<MqttApplicationMessage>();
        using var broker = new MqttFactory().CreateMqttServer();
        await broker.StartAsync(new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port)
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointBoundIPV6Address(IPAddress.IPv6Loopback)
            .WithApplicationMessageInterceptor(m => messages.Writer.TryWrite(m.ApplicationMessage)).Build());
        config.MqttBrokerHost = IPAddress.Loopback.ToString();
        config.MqttBrokerUseTls = false;
        config.MqttBrokerPort = port;
        config.MqttImagePublisherQoSLevel = 1;
        config.MqttDefaultRetain = !retain;
        config.MqttImagePublisherRetain = retain;
        config.MqttImagePublisherMetdataTopic = "frames/metadata";
        config.MqttImagePublisherImageTopic = "frames/image";
        config.MqttImageTypesSelected = "BIAS,LIGHT";
        config.ImageServiceFormat = (byte)format;
        config.ImageServiceImageScaling = 50;

        var mediator = Substitute.For<IImageSaveMediator>();
        var factory = Substitute.For<IImageDataFactory>();
        var raw = Substitute.For<IImageData>();
        var rendered = Substitute.For<IRenderedImage>();
        var bitmap = BitmapSource.Create(8, 8, 96, 96, PixelFormats.Gray8, null, new byte[64], 8);
        bitmap.Freeze();
        rendered.Image.Returns(bitmap);
        rendered.Stretch(default, default, default).ReturnsForAnyArgs(Task.FromResult(rendered));
        raw.RenderImage().Returns(rendered);
        profiles.ActiveProfile.CameraSettings.RawConverter.Returns(RawConverterEnum.FREEIMAGE);
        var rendering = Signal();
        var release = Signal();
        factory.CreateFromFile(default, default, default, default, default).ReturnsForAnyArgs(async call => {
            rendering.TrySetResult();
            await release.Task.WaitAsync(call.Arg<CancellationToken>());
            return raw;
        });
        var handler = new ImageEventHandler(profiles, mediator, factory);

        void Save(string name, string type) {
            var frame = Frame(name, type);
            frame.Statistics = Substitute.For<IImageStatistics>();
            frame.Statistics.Mean.Returns(321);
            mediator.ImageSaved += Raise.EventWith(mediator, frame);
        }
        async Task<MqttApplicationMessage> ReadMessage() => await messages.Reader.ReadAsync().AsTask().WaitAsync(Timeout);

        handler.Start();
        try {
            Save("disabled", "LIGHT");
            config.MqttImagePubliserEnabled = config.MqttImagePubliserMetadataOnly = true;
            Save("excluded", "FLAT");
            Save("metadata", "BIAS");
            var meta = await ReadMessage();
            var json = JObject.Parse(Encoding.UTF8.GetString(meta.Payload));
            Assert.That(meta.Topic, Is.EqualTo("frames/metadata"));
            Assert.That((int)meta.QualityOfServiceLevel, Is.EqualTo(1));
            Assert.That(meta.Retain, Is.EqualTo(retain));
            Assert.That((string)json["ImagePath"], Is.EqualTo(Path.GetFullPath("metadata.fits")));
            Assert.That((string)json["ImageMetaData"]["Image"]["ImageType"], Is.EqualTo("BIAS"));
            Assert.That((double)json["ImageStatistics"]["Mean"], Is.EqualTo(321));
            Assert.That((int)json["StarDetectionAnalysis"]["DetectedStars"], Is.EqualTo(7));
            Assert.That(factory.ReceivedCalls(), Is.Empty);

            config.MqttImagePubliserMetadataOnly = false;
            Save("withImage", "LIGHT");
            await rendering.Task.WaitAsync(Timeout);
            var nextProfile = Substitute.For<IProfile>();
            nextProfile.PluginSettings.Returns(new PluginSettings());
            profiles.ActiveProfile.Returns(nextProfile);
            profiles.ProfileChanged += Raise.EventWith(EventArgs.Empty);
            config.MqttBrokerHost = IPAddress.Loopback.ToString();
            config.MqttBrokerPort = 0;
            config.MqttImagePublisherMetdataTopic = "other/metadata";
            config.MqttImagePublisherImageTopic = "other/image";
            config.ImageServiceImageScaling = 100;
            Assert.That(config.MqttImagePubliserEnabled, Is.False);
            Save("otherDisabled", "LIGHT");
            release.SetResult();
            meta = await ReadMessage();
            Assert.That(meta.Topic, Is.EqualTo("frames/metadata"));
            Assert.That((string)JObject.Parse(Encoding.UTF8.GetString(meta.Payload))["ImagePath"], Is.EqualTo(Path.GetFullPath("withImage.fits")));
            var image = await ReadMessage();
            Assert.That(image.Topic, Is.EqualTo("frames/image"));
            Assert.That(image.Retain, Is.EqualTo(retain));
            using var content = new MemoryStream(image.Payload);
            var decoded = BitmapDecoder.Create(content, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.That(decoded, format == ImageFormatEnum.PNG ? Is.TypeOf<PngBitmapDecoder>() : Is.TypeOf<JpegBitmapDecoder>());
            Assert.That((decoded.Frames[0].PixelWidth, decoded.Frames[0].PixelHeight), Is.EqualTo((4, 4)));
            Assert.That(factory.ReceivedCalls().Count(), Is.EqualTo(1));
            await factory.Received(1).CreateFromFile(Path.GetFullPath("withImage.fits"), Arg.Any<int>(), Arg.Any<bool>(),
                RawConverterEnum.FREEIMAGE, Arg.Any<CancellationToken>());
            config.MqttBrokerPort = port;
            config.MqttImagePubliserEnabled = config.MqttImagePubliserMetadataOnly = true;
            Save("nextProfile", "LIGHT");
            var next = await ReadMessage();
            Assert.That(next.Topic, Is.EqualTo("other/metadata"));
            Assert.That((string)JObject.Parse(Encoding.UTF8.GetString(next.Payload))["ImagePath"], Does.EndWith("nextProfile.fits"));
        } finally {
            await handler.StopAsync().WaitAsync(Timeout);
            await broker.StopAsync();
        }
    }
}
