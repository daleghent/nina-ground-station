#region "copyright"

/*
    Copyright (c) 2021-2026 Dale Ghent <daleg@elemental.org>

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/
*/

#endregion "copyright"

using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;

namespace DaleGhent.NINA.GroundStation.Images {
    // These four properties also form the MQTT metadata message.
    internal sealed class ImageData(ImageSavedEventArgs frame) {
        public ImageMetaData ImageMetaData { get; } = frame.MetaData;
        public IImageStatistics ImageStatistics { get; } = frame.Statistics;
        public IStarDetectionAnalysis StarDetectionAnalysis { get; } = frame.StarDetectionAnalysis;
        public string ImagePath { get; } = frame.PathToImage.LocalPath;
    }

    internal sealed record EncodedImage(byte[] Bytes, string MimeType, string FileExtension);
}
