#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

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
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DaleGhent.NINA.GroundStation.Images {
    public class ImageEventHandler(IProfileService profileService, IImageSaveMediator imageSaveMediator, IImageDataFactory imageDataFactory) {
        private readonly IProfileService profileService = profileService;
        private readonly IImageSaveMediator imageSaveMediator = imageSaveMediator;
        private readonly IImageDataFactory imageDataFactory = imageDataFactory;

        public void Start() {
            Stop();
            imageSaveMediator.ImageSaved += ImageSaveMeditator_ImageSaved;
        }

        public void Stop() {
            imageSaveMediator.ImageSaved -= ImageSaveMeditator_ImageSaved;
            ImageService.Instance.Image.Bitmap.Dispose();
        }

        private async void ImageSaveMeditator_ImageSaved(object sender, ImageSavedEventArgs msg) {
            try {
                var imageType = msg.MetaData.Image.ImageType;
                var publishToMqtt = MqttEvents.WantsFrame(imageType);
                var publishMqttImage = publishToMqtt && !GroundStation.GroundStationConfig.MqttImagePubliserMetadataOnly;
                if (publishToMqtt && !publishMqttImage) {
                    _ = MqttEvents.PublishFrame(msg);
                }

                if (!publishMqttImage && !DiscordWebhookEvents.WantsImage(imageType) && !SlackEvents.WantsImage(imageType)) {
                    return;
                }

                var bitDepth = (int)profileService.ActiveProfile.CameraSettings.BitDepth;
                var rawConverter = profileService.ActiveProfile.CameraSettings.RawConverter;
                var stretchFactor = profileService.ActiveProfile.ImageSettings.AutoStretchFactor;
                var blackClipping = profileService.ActiveProfile.ImageSettings.BlackClipping;
                var unlinkedStretch = profileService.ActiveProfile.ImageSettings.UnlinkedStretch;
                var bayerPattern = msg.MetaData.Camera.SensorType;
                var isBayered = bayerPattern > SensorType.Monochrome;

                var imageData = await imageDataFactory.CreateFromFile(msg.PathToImage.LocalPath, bitDepth, isBayered, rawConverter);
                var renderedImage = imageData.RenderImage();

                if (isBayered && profileService.ActiveProfile.ImageSettings.DebayerImage) {
                    renderedImage = renderedImage.Debayer(saveColorChannels: unlinkedStretch, bayerPattern: bayerPattern);
                }

                renderedImage = await renderedImage.Stretch(stretchFactor, blackClipping, unlinkedStretch);
                BitmapFrame bitmapFrame;

                if (GroundStation.GroundStationConfig.ImageServiceImageScaling < 100) {
                    var scaling = GroundStation.GroundStationConfig.ImageServiceImageScaling / 100d;

                    var transform = new ScaleTransform(scaling, scaling);
                    var scaledBitmap = new TransformedBitmap(renderedImage.Image, transform);
                    bitmapFrame = BitmapFrame.Create(scaledBitmap);
                } else {
                    bitmapFrame = BitmapFrame.Create(renderedImage.Image);
                }

                string contentType = string.Empty;
                string fileExtension = string.Empty;
                using var memoryStream = new MemoryStream();

                switch ((ImageFormatEnum)GroundStation.GroundStationConfig.ImageServiceFormat) {
                    case ImageFormatEnum.JPEG:
                        var jpegBitmap = new JpegBitmapEncoder() {
                            QualityLevel = GroundStation.GroundStationConfig.ImageServiceJpegQuality,
                        };
                        jpegBitmap.Frames.Add(BitmapFrame.Create(bitmapFrame));
                        jpegBitmap.Save(memoryStream);
                        contentType = "image/jpeg";
                        fileExtension = "jpg";
                        break;

                    case ImageFormatEnum.PNG:
                        var pngBitmap = new PngBitmapEncoder();
                        pngBitmap.Frames.Add(bitmapFrame);
                        pngBitmap.Save(memoryStream);
                        contentType = "image/png";
                        fileExtension = "png";
                        break;
                }

                memoryStream.Position = 0;
                var image = new ImageData() {
                    Bitmap = memoryStream,
                    ImageMetaData = msg.MetaData,
                    ImageMimeType = contentType,
                    ImageFileExtension = fileExtension,
                    ImageStatistics = msg.Statistics,
                    StarDetectionAnalysis = msg.StarDetectionAnalysis,
                    ImagePath = msg.PathToImage.LocalPath,
                };

                if (publishMqttImage) {
                    _ = MqttEvents.PublishFrame(msg, memoryStream.ToArray(), contentType);
                }
                ImageService.Instance.Image = image;
            } catch (Exception ex) {
                Logger.Error($"Exception: {ex.Message} {ex.StackTrace}");
            }
        }
    }
}
