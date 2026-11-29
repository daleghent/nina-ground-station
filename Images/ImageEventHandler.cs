#region "copyright"

/*
    Copyright (c) 2024 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using DaleGhent.NINA.GroundStation.DiscordWebhook;
using DaleGhent.NINA.GroundStation.Mqtt;
using DaleGhent.NINA.GroundStation.Slack;
using NINA.Core.Enum;
using NINA.Core.Utility;
using NINA.Image.Interfaces;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DaleGhent.NINA.GroundStation.Images {
    public class ImageEventHandler(IProfileService profileService, IImageSaveMediator imageSaveMediator, IImageDataFactory imageDataFactory) {
        private readonly object sync = new();
        private ImageService service;
        private Task shutdown = Task.CompletedTask;

        public void Start() {
            lock (sync) {
                if (service != null) return;
                service = new ImageService(profileService, CaptureRenderer, DiscordWebhookEvents.CapturePublisher,
                    SlackEvents.CapturePublisher, MqttEvents.CapturePublisher);
                imageSaveMediator.ImageSaved += OnImageSaved;
            }
        }

        public Task StopAsync() {
            lock (sync) {
                if (service != null) {
                    imageSaveMediator.ImageSaved -= OnImageSaved;
                    shutdown = service.StopAsync();
                    service = null;
                }
                return shutdown;
            }
        }

        private void OnImageSaved(object sender, ImageSavedEventArgs saved) {
            try {
                lock (sync) {
                    service?.Enqueue(saved);
                }
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }

        private ImageRenderer CaptureRenderer(IProfile profile) {
            var settings = profile.ImageSettings;
            var camera = profile.CameraSettings;
            var bitDepth = (int)camera.BitDepth;
            var rawConverter = camera.RawConverter;
            var debayer = settings.DebayerImage;
            var unlinked = settings.UnlinkedStretch;
            var stretch = settings.AutoStretchFactor;
            var clipping = settings.BlackClipping;
            var config = GroundStation.GroundStationConfig;
            var scale = config.ImageServiceImageScaling / 100d;
            var format = (ImageFormatEnum)config.ImageServiceFormat;
            var quality = config.ImageServiceJpegQuality;
            return async (frame, token) => {
                var pattern = frame.ImageMetaData.Camera.SensorType;
                var isBayered = pattern > SensorType.Monochrome;
                var data = await imageDataFactory.CreateFromFile(frame.ImagePath, bitDepth, isBayered, rawConverter, token);
                var rendered = data.RenderImage();
                if (isBayered && debayer) {
                    rendered = rendered.Debayer(saveColorChannels: unlinked, bayerPattern: pattern);
                }
                rendered = await rendered.Stretch(stretch, clipping, unlinked);
                token.ThrowIfCancellationRequested();
                return Encode(rendered.Image, scale, format, quality);
            };
        }

        private static EncodedImage Encode(BitmapSource bitmap, double scale, ImageFormatEnum format, int quality) {
            if (scale < 1) {
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }

            BitmapEncoder encoder = format switch {
                ImageFormatEnum.JPEG => new JpegBitmapEncoder { QualityLevel = quality },
                ImageFormatEnum.PNG => new PngBitmapEncoder(),
                _ => throw new InvalidOperationException($"Unknown image format {format}"),
            };

            using var output = new MemoryStream();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(output);
            var bytes = output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
            return format == ImageFormatEnum.JPEG
                ? new EncodedImage(bytes, "image/jpeg", "jpg")
                : new EncodedImage(bytes, "image/png", "png");
        }
    }
}
