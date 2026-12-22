using System;
using System.IO;
using Microsoft.Xna.Framework.Content.Pipeline;
using Microsoft.Xna.Framework.Content.Pipeline.Graphics;
using Microsoft.Xna.Framework.Content.Pipeline.Processors;
using Microsoft.Xna.Framework.Graphics;

namespace ShaderCompiler
{
    internal sealed class ConsoleBuildLogger : ContentBuildLogger
    {
        public override void LogMessage(string message, params object[] messageArgs)
            => Console.WriteLine("[INFO] " + string.Format(message, messageArgs));

        public override void LogImportantMessage(string message, params object[] messageArgs)
            => Console.WriteLine("[IMP]  " + string.Format(message, messageArgs));

        public override void LogWarning(string helpLink, ContentIdentity contentIdentity, string message, params object[] messageArgs)
            => Console.WriteLine("[WARN] " + string.Format(message, messageArgs));
    }

    internal sealed class MinimalEffectContext : ContentProcessorContext
    {
        private readonly ContentBuildLogger _logger = new ConsoleBuildLogger();
        private readonly string _outputFile;

        public MinimalEffectContext(string outputFile) => _outputFile = outputFile;

        public override TargetPlatform TargetPlatform => TargetPlatform.Windows;
        public override GraphicsProfile TargetProfile => GraphicsProfile.HiDef;
        public override string BuildConfiguration => "Release";
        public override string IntermediateDirectory => Path.GetTempPath();
        public override string OutputDirectory => Path.GetDirectoryName(_outputFile) ?? Path.GetTempPath();
        public override string OutputFilename => _outputFile;
        public override OpaqueDataDictionary Parameters => new OpaqueDataDictionary();
        public override ContentBuildLogger Logger => _logger;
        public override void AddDependency(string filename) { }
        public override void AddOutputFile(string filename) { }

        public override TOutput Convert<TInput, TOutput>(TInput input, string processorName, OpaqueDataDictionary processorParameters)
            => throw new NotSupportedException();

        public override TOutput BuildAndLoadAsset<TInput, TOutput>(ExternalReference<TInput> sourceAsset, string processorName, OpaqueDataDictionary processorParameters, string importerName)
            => throw new NotSupportedException();

        public override ExternalReference<TOutput> BuildAsset<TInput, TOutput>(ExternalReference<TInput> sourceAsset, string processorName, OpaqueDataDictionary processorParameters, string importerName, string assetName)
            => throw new NotSupportedException();
    }

    internal static class Program
    {
        private static int Main(string[] args)
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: ShaderCompiler <input.fx> <output.fxb>");
                return 2;
            }

            string inputPath = Path.GetFullPath(args[0]);
            string outputPath = Path.GetFullPath(args[1]);
            if (!File.Exists(inputPath))
            {
                Console.Error.WriteLine($"Input shader not found: {inputPath}");
                return 1;
            }

            try
            {
                var content = new EffectContent
                {
                    EffectCode = File.ReadAllText(inputPath),
                    Identity = new ContentIdentity(inputPath)
                };

                var processor = new EffectProcessor();
                CompiledEffectContent compiled = processor.Process(content, new MinimalEffectContext(outputPath));
                byte[] bytecode = compiled.GetEffectCode();

                string outDir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(outDir))
                    Directory.CreateDirectory(outDir);

                File.WriteAllBytes(outputPath, bytecode);
                uint magic = bytecode.Length >= 4 ? BitConverter.ToUInt32(bytecode, 0) : 0;
                Console.WriteLine($"Compiled {Path.GetFileName(inputPath)} -> {outputPath} ({bytecode.Length} bytes, magic=0x{magic:X8})");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("Shader compilation failed: " + ex);
                return 1;
            }
        }
    }
}
