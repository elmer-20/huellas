using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AdmisionBiometrica;

public static class FingerprintImportFiles
{
    public static (Dictionary<string, string> Derechas, Dictionary<string, string> Izquierdas) Read(string folder)
    {
        var extensions = new HashSet<string>(new[] { ".jpg", ".jpeg", ".png", ".bmp" }, StringComparer.OrdinalIgnoreCase);
        var photoFolders = new HashSet<string>(new[] { "faces", "fotos", "photos" }, StringComparer.OrdinalIgnoreCase);
        if (photoFolders.Contains(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))))
            throw new Exception("Seleccione la carpeta fingers, no la carpeta de fotografías.");
        var right = new Dictionary<string, string>();
        var left = new Dictionary<string, string>();
        foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            if (!extensions.Contains(Path.GetExtension(path))) continue;
            var relative = Path.GetRelativePath(folder, path);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).SkipLast(1).Any(photoFolders.Contains)) continue;
            var name = Path.GetFileNameWithoutExtension(path).Trim().ToLowerInvariant();
            bool isLeft = name.EndsWith("x") && name.Length > 1;
            string dni = isLeft ? name[..^1] : name;
            if (dni.Length == 0 || !dni.All(char.IsDigit)) continue;
            var target = isLeft ? left : right;
            if (target.TryGetValue(dni, out var previous))
                throw new Exception($"Hay varias capturas del DNI {dni}, mano {(isLeft ? "izquierda" : "derecha")}, en carpetas distintas. Seleccione la carpeta fingers del proceso o etapa que desea importar. No se reemplazarán archivos silenciosamente. Archivos: {Path.GetRelativePath(folder, previous)} y {relative}");
            target.Add(dni, path);
        }
        return (right, left);
    }
}
