using Flyleaf.FFmpeg;
using System;
using System.Threading;
using static Flyleaf.FFmpeg.Raw;

namespace InfoPanel.Video
{
    /// <summary>Receives one output frame as tightly packed BGRA pixels.</summary>
    public delegate void DecodedFrameHandler(ReadOnlySpan<byte> bgra, int width, int height);

    /// <summary>
    /// Decodes a whole video file in-process with the FFmpeg libraries that Flyleaf already loads
    /// (the bundled ffmpeg.exe is a decode-only build without any encoders, so it cannot output
    /// frames). Frames are scaled to the requested size and resampled to a constant frame rate.
    /// Requires Flyleaf's Engine to be started (it registers the native library resolver).
    /// </summary>
    public static unsafe class InProcessVideoDecoder
    {
        private const int AVERROR_EAGAIN = -11;
        private const long AV_NOPTS_VALUE = long.MinValue;

        /// <summary>
        /// Decodes <paramref name="path"/> once from start to end and calls <paramref name="onFrame"/>
        /// for every output frame at <paramref name="fps"/>. Throws on failure.
        /// </summary>
        public static void Decode(string path, int width, int height, double fps, double sourceFps,
            CancellationToken token, DecodedFrameHandler onFrame)
        {
            using var session = new Session(width, height, fps, sourceFps, onFrame);
            session.Run(path, token);
        }

        private sealed class Session : IDisposable
        {
            private readonly int _width;
            private readonly int _height;
            private readonly double _fps;
            private readonly double _sourceFps;
            private readonly DecodedFrameHandler _onFrame;
            private readonly byte[] _output;

            private AVFormatContext* _format;
            private AVCodecContext* _codec;
            private AVPacket* _packet;
            private AVFrame* _frame;
            private SwsContext* _sws;
            private int _swsWidth;
            private int _swsHeight;
            private int _swsFormat = -1;

            private double _timeBase;
            private long _firstPts = AV_NOPTS_VALUE;
            private long _decodedFrames;
            private long _nextOutputIndex;

            public Session(int width, int height, double fps, double sourceFps, DecodedFrameHandler onFrame)
            {
                _width = width;
                _height = height;
                _fps = fps;
                _sourceFps = sourceFps > 0 ? sourceFps : fps;
                _onFrame = onFrame;
                _output = new byte[width * height * 4];
            }

            public void Run(string path, CancellationToken token)
            {
                AVFormatContext* format = null;
                Check(avformat_open_input(&format, path, null, null), "avformat_open_input");
                _format = format;
                Check(avformat_find_stream_info(_format, null), "avformat_find_stream_info");

                AVCodec* decoder = null;
                int streamIndex = av_find_best_stream(_format, AVMediaType.Video, -1, -1, &decoder, 0);
                Check(streamIndex, "av_find_best_stream");
                if (decoder == null)
                    throw new InvalidOperationException("No decoder for the video stream.");

                AVStream* stream = _format->streams[streamIndex];
                _timeBase = stream->time_base.Den != 0 ? (double)stream->time_base.Num / stream->time_base.Den : 0;

                _codec = avcodec_alloc_context3(decoder);
                if (_codec == null)
                    throw new InvalidOperationException("avcodec_alloc_context3 failed.");

                Check(avcodec_parameters_to_context(_codec, stream->codecpar), "avcodec_parameters_to_context");
                _codec->thread_count = 2;

                // Showing far fewer frames than the source has: B-frames are never referenced, skip them.
                if (_sourceFps >= _fps * 2)
                    _codec->skip_frame = AVDiscard.Nonref;

                Check(avcodec_open2(_codec, decoder, null), "avcodec_open2");

                _packet = av_packet_alloc();
                _frame = av_frame_alloc();
                if (_packet == null || _frame == null)
                    throw new InvalidOperationException("Allocation failed.");

                while (!token.IsCancellationRequested)
                {
                    int read = av_read_frame(_format, _packet);
                    if (read < 0)
                        break; // end of file (or read error: keep what we have)

                    if (_packet->stream_index == streamIndex)
                    {
                        int sent = avcodec_send_packet(_codec, _packet);
                        while (sent == AVERROR_EAGAIN)
                        {
                            ReceiveFrames();
                            sent = avcodec_send_packet(_codec, _packet);
                        }
                    }

                    av_packet_unref(_packet);
                    ReceiveFrames();
                }

                token.ThrowIfCancellationRequested();

                // Flush the decoder.
                avcodec_send_packet(_codec, null);
                ReceiveFrames();
            }

            private void ReceiveFrames()
            {
                while (avcodec_receive_frame(_codec, _frame) >= 0)
                {
                    OnDecodedFrame();
                    av_frame_unref(_frame);
                }
            }

            private void OnDecodedFrame()
            {
                long pts = _frame->best_effort_timestamp;
                if (pts == AV_NOPTS_VALUE)
                    pts = _frame->pts;

                double seconds;
                if (pts == AV_NOPTS_VALUE || _timeBase <= 0)
                {
                    seconds = _decodedFrames / _sourceFps;
                }
                else
                {
                    if (_firstPts == AV_NOPTS_VALUE)
                        _firstPts = pts;
                    seconds = (pts - _firstPts) * _timeBase;
                }
                _decodedFrames++;

                // Constant-rate output: this frame fills every output slot up to its timestamp.
                bool scaled = false;
                while (_nextOutputIndex / _fps <= seconds + 0.5 / _fps)
                {
                    if (!scaled)
                    {
                        Scale();
                        scaled = true;
                    }

                    _onFrame(_output, _width, _height);
                    _nextOutputIndex++;
                }
            }

            private void Scale()
            {
                int srcWidth = _frame->width;
                int srcHeight = _frame->height;
                int srcFormat = _frame->format;

                if (_sws == null || srcWidth != _swsWidth || srcHeight != _swsHeight || srcFormat != _swsFormat)
                {
                    if (_sws != null)
                        sws_freeContext(_sws);

                    _sws = sws_getContext(srcWidth, srcHeight, (AVPixelFormat)srcFormat,
                        _width, _height, AVPixelFormat.Bgra, SwsFlags.Bilinear, null, null, null);
                    if (_sws == null)
                        throw new InvalidOperationException($"sws_getContext failed for format {srcFormat}.");

                    _swsWidth = srcWidth;
                    _swsHeight = srcHeight;
                    _swsFormat = srcFormat;
                }

                var srcData = new byte*[8];
                var srcStride = new int[8];
                for (int i = 0; i < 8; i++)
                {
                    srcData[i] = (byte*)_frame->data[i];
                    srcStride[i] = _frame->linesize[i];
                }

                fixed (byte* dst = _output)
                {
                    var dstData = new byte*[] { dst, null, null, null };
                    var dstStride = new int[] { _width * 4, 0, 0, 0 };
                    sws_scale(_sws, srcData, srcStride, 0, srcHeight, dstData, dstStride);
                }
            }

            private static void Check(int result, string what)
            {
                if (result < 0)
                    throw new InvalidOperationException($"{what} failed ({result}).");
            }

            public void Dispose()
            {
                if (_sws != null)
                {
                    sws_freeContext(_sws);
                    _sws = null;
                }

                if (_frame != null)
                {
                    var frame = _frame;
                    av_frame_free(&frame);
                    _frame = null;
                }

                if (_packet != null)
                {
                    var packet = _packet;
                    av_packet_free(&packet);
                    _packet = null;
                }

                if (_codec != null)
                {
                    var codec = _codec;
                    avcodec_free_context(&codec);
                    _codec = null;
                }

                if (_format != null)
                {
                    var format = _format;
                    avformat_close_input(&format);
                    _format = null;
                }
            }
        }
    }
}
