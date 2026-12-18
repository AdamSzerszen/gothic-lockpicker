using OpenCvSharp;

namespace GothicLockpicker.Vision.Capture;

/// <summary>
/// Frames from a single image file or a folder of images (png/jpg/bmp, sorted by name).
/// Each call returns the next file; with <see cref="Loop"/> it wraps around, otherwise it returns null at the end.
/// A single file is returned forever. White bottom/right padding (screenshot tool quirk) is cropped by default.
/// </summary>
public sealed class FileFrameSource : IFrameSource
{
    private static readonly string[] Extensions = [".png", ".jpg", ".jpeg", ".bmp"];
    private readonly object _gate = new();
    private readonly IReadOnlyList<string> _files;
    private readonly bool _cropWhitePadding;
    private int _index;

    public FileFrameSource(string path, bool loop = false, bool cropWhitePadding = true)
    {
        _cropWhitePadding = cropWhitePadding;
        if (Directory.Exists(path))
        {
            _files = Directory.EnumerateFiles(path)
                .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            Loop = loop;
        }
        else if (File.Exists(path))
        {
            _files = [path];
            Loop = true;
        }
        else
        {
            throw new FileNotFoundException("Image file or folder not found.", path);
        }

        Name = $"files:{path}";
    }

    public string Name { get; }
    public bool Loop { get; }
    public IReadOnlyList<string> Files => _files;

    /// <summary>Path of the file returned by the last successful <see cref="TryCapture"/>.</summary>
    public string? CurrentFile { get; private set; }

    public CapturedFrame? TryCapture()
    {
        lock (_gate)
        {
            while (_files.Count > 0)
            {
                if (_index >= _files.Count)
                {
                    if (!Loop)
                        return null;
                    _index = 0;
                }

                var file = _files[_index++];
                var mat = LoadBgr(file);
                if (mat is null)
                    continue;
                if (_cropWhitePadding)
                {
                    var cropped = ImageUtil.CropWhitePadding(mat);
                    mat.Dispose();
                    mat = cropped;
                }

                CurrentFile = file;
                return new CapturedFrame(mat, DateTimeOffset.Now);
            }

            return null;
        }
    }

    /// <summary>Loads an image as BGR 8UC3, or null if unreadable. Handles non-ASCII paths.</summary>
    public static Mat? LoadBgr(string file)
    {
        try
        {
            var bytes = File.ReadAllBytes(file);
            var mat = Cv2.ImDecode(bytes, ImreadModes.Color);
            if (mat.Empty())
            {
                mat.Dispose();
                return null;
            }

            return mat;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Dispose()
    {
    }
}
