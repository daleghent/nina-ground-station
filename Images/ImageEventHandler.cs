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
                service = new ImageService(RenderAndEncode, DiscordWebhookEvents.PostImageToDiscord, SlackEvents.PostImageToSlack, MqttEvents.PublishFrame);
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

        private async Task<EncodedImage> RenderAndEncode(ImageData frame, CancellationToken token) {
            var profile = profileService.ActiveProfile;
            var settings = profile.ImageSettings;
            var bayerPattern = frame.ImageMetaData.Camera.SensorType;
            var isBayered = bayerPattern > SensorType.Monochrome;
            var camera = profile.CameraSettings;
            var data = await imageDataFactory.CreateFromFile(frame.ImagePath, (int)camera.BitDepth, isBayered, camera.RawConverter, token);
            var rendered = data.RenderImage();
            if (isBayered && settings.DebayerImage) {
                rendered = rendered.Debayer(saveColorChannels: settings.UnlinkedStretch, bayerPattern: bayerPattern);
            }
            rendered = await rendered.Stretch(settings.AutoStretchFactor, settings.BlackClipping, settings.UnlinkedStretch);
            token.ThrowIfCancellationRequested();
            return Encode(rendered.Image);
        }

        private static EncodedImage Encode(BitmapSource bitmap) {
            var config = GroundStation.GroundStationConfig;
            var scale = config.ImageServiceImageScaling / 100d;
            if (scale < 1) {
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }

            var format = (ImageFormatEnum)config.ImageServiceFormat;
            BitmapEncoder encoder = format switch {
                ImageFormatEnum.JPEG => new JpegBitmapEncoder { QualityLevel = config.ImageServiceJpegQuality },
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
