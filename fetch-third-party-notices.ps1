$ErrorActionPreference = "Stop"

$items = @(
    @{
        Name = "GTranslate"
        Version = "2.3.1"
        License = "MIT License"
        Project = "https://github.com/d4n3436/GTranslate"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/d4n3436/GTranslate/master/LICENSE" }
        )
    },
    @{
        Name = "NLog"
        Version = "5.0.4"
        License = "BSD 3-Clause License"
        Project = "https://github.com/NLog/NLog"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/NLog/NLog/dev/LICENSE.txt" }
        )
    },
    @{
        Name = "RapidOcrNet"
        Version = "3.0.0"
        License = "Apache License 2.0"
        Project = "https://github.com/BobLd/RapidOcrNet"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/BobLd/RapidOcrNet/master/LICENSE.txt" },
            @{ Label = "NOTICE"; Url = "https://raw.githubusercontent.com/BobLd/RapidOcrNet/master/NOTICE.txt" }
        )
    },
    @{
        Name = "Velopack"
        Version = "1.2.0"
        License = "MIT License"
        Project = "https://github.com/velopack/velopack"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/velopack/velopack/develop/LICENSE" }
        )
    },
    @{
        Name = "PaddleOCR Models"
        Version = "PP-OCRv5 / PP-OCRv6 models used by OverTranslate"
        License = "Apache License 2.0"
        Project = "https://github.com/PaddlePaddle/PaddleOCR"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/PaddlePaddle/PaddleOCR/main/LICENSE" }
        )
    },
    @{
        Name = "OpenThai OCR (Thai language pack, downloaded separately)"
        Version = "iapp/OpenThai2.2-OCR-Text-20261127, v2.2.1"
        License = "Apache License 2.0"
        Project = "https://huggingface.co/iapp/OpenThai2.2-OCR-Text-20261127"
        Note = "Only rec.onnx and rec_dict.txt are used, with OverTranslate's shared detector and RapidOcrNet runtime. Not included in the installer; downloaded on request."
        Files = @(
            @{ Label = "LICENSE"; Url = "https://www.apache.org/licenses/LICENSE-2.0.txt" },
            @{ Label = "NOTICE"; Url = "https://huggingface.co/iapp/OpenThai2.2-OCR-Text-20261127/raw/v2.2.1/NOTICE" }
        )
    },
    @{
        Name = "ONNX Runtime (DirectML)"
        Version = "1.24.4 (native); Microsoft.ML.OnnxRuntime.Managed 1.27.0"
        License = "MIT License"
        Project = "https://github.com/microsoft/onnxruntime"
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/microsoft/onnxruntime/v1.24.4/LICENSE" }
        )
    },
    @{
        Name = "DirectML"
        Version = "Microsoft.AI.DirectML 1.15.4 (DirectML.dll, pulled in by ONNX Runtime DirectML)"
        License = "Microsoft Software License Terms (DirectML redistributable)"
        Project = "https://github.com/microsoft/DirectML"
        Files = @(
            @{ Label = "LICENSE.txt"; Url = "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/1.15.4/microsoft.ai.directml.1.15.4.nupkg"; Entry = "LICENSE.txt" },
            @{ Label = "ThirdPartyNotices.txt"; Url = "https://api.nuget.org/v3-flatcontainer/microsoft.ai.directml/1.15.4/microsoft.ai.directml.1.15.4.nupkg"; Entry = "ThirdPartyNotices.txt" }
        )
    },
    @{
        Name = "OpenCV (ported source)"
        Version = "4.13.0"
        License = "Apache License 2.0; inpaint.cpp also carries the Intel License Agreement"
        Project = "https://github.com/opencv/opencv"
        Note = "OverTranslate does not ship OpenCV binaries. src/OverTranslate/Imaging ports two parts of OpenCV 4.13.0 to C#: image resizing (modules/imgproc/src/resize.cpp) and Navier-Stokes inpainting; the inpainting port comes from modules/photo/src/inpaint.cpp, whose original license header is reproduced below."
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/opencv/opencv/4.13.0/LICENSE" },
            @{ Label = "Intel License Agreement"; Url = "https://raw.githubusercontent.com/opencv/opencv/4.13.0/modules/photo/src/inpaint.cpp"; Until = "//M*/" }
        )
    },
    @{
        Name = "comic-text-and-bubble-detector (manga models, downloaded separately)"
        Version = "ogkalu/comic-text-and-bubble-detector, RT-DETR-v2 r50vd"
        License = "Apache License 2.0"
        Project = "https://huggingface.co/ogkalu/comic-text-and-bubble-detector"
        Note = "Modified by OverTranslate: the published detector.onnx converted to fp16 (TopK, GatherElements and Cast kept in fp32; duplicate Cast nodes removed). Not included in the installer; downloaded on request as detector.fp16.onnx."
        Files = @(
            @{ Label = "LICENSE"; Url = "https://www.apache.org/licenses/LICENSE-2.0.txt" }
        )
    },
    @{
        Name = "manga-ocr (manga models, downloaded separately)"
        Version = "kha-white/manga-ocr-base"
        License = "Apache License 2.0"
        Project = "https://github.com/kha-white/manga-ocr"
        Note = "Architecture and initial weights of manga-ocr-base-CPT-flex below. Manga model set version 1 shipped this model, exported to ONNX in fp16 with the decoder split into a cross-attention graph and a single-step graph with a key/value cache; version 2 replaces it with manga-ocr-base-CPT-flex."
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/kha-white/manga-ocr/master/LICENSE" }
        )
    },
    @{
        Name = "manga-ocr-base-CPT-flex (manga models, downloaded separately)"
        Version = "muscgab/manga-ocr-base-CPT-flex, revision 9cc15742f8dc37cb5222a6569839bc774dfc0392"
        License = "Creative Commons Attribution-NonCommercial-ShareAlike 4.0 International"
        Project = "https://huggingface.co/muscgab/manga-ocr-base-CPT-flex"
        Note = "By muscgab; use, conversion and redistribution in OverTranslate agreed at https://huggingface.co/muscgab/manga-ocr-base-CPT/discussions/1. Modified by OverTranslate: the published weights exported to ONNX in fp16, with an aspect-preserving patch input for the encoder and the decoder split into a cross-attention graph and a single-step graph with a key/value cache and a memory mask; vocab.txt is the BERT special tokens followed by the model's 6817 characters. The converted files are distributed under the same license at https://huggingface.co/hon-lu/manga-ocr-base-CPT-flex-onnx-fp16. Not included in the installer; downloaded on request."
        Files = @(
            @{ Label = "LICENSE_MODEL"; Url = "https://huggingface.co/muscgab/manga-ocr-base-CPT-flex/raw/9cc15742f8dc37cb5222a6569839bc774dfc0392/LICENSE_MODEL" }
            @{ Label = "NOTICE.md"; Url = "https://huggingface.co/muscgab/manga-ocr-base-CPT-flex/raw/9cc15742f8dc37cb5222a6569839bc774dfc0392/NOTICE.md" }
        )
    },
    @{
        Name = "CRAFT (manga models, downloaded separately)"
        Version = "clovaai/CRAFT-pytorch, craft_mlt_25k weights"
        License = "MIT License"
        Project = "https://github.com/clovaai/CRAFT-pytorch"
        Note = "Modified by OverTranslate: the craft_mlt_25k weights (the file EasyOCR redistributes in its releases) exported to ONNX and converted to fp16 with float32 inputs and outputs. Not included in the installer; downloaded on request as craft.fp16.onnx."
        Files = @(
            @{ Label = "LICENSE"; Url = "https://raw.githubusercontent.com/clovaai/CRAFT-pytorch/master/LICENSE" }
        )
    },
    @{
        Name = "SCOWL (Spell Checker Oriented Word Lists)"
        Version = "2020.12.07"
        License = "MIT-like (Kevin Atkinson), with public-domain and WordNet sources"
        Project = "http://wordlist.aspell.net/"
        Note = "The English, American, British and Canadian word lists up to size 60, words of two to five letters only, lower case, embedded as english-short-words.txt (made by tools/build-short-words.py)."
        Files = @(
            @{ Label = "Copyright"; Url = "https://raw.githubusercontent.com/en-wl/wordlist/v1/scowl/Copyright" }
        )
    }
)

$separator = "-" * 79
$builder = New-Object System.Text.StringBuilder

[void]$builder.AppendLine("THIRD-PARTY NOTICES")
[void]$builder.AppendLine()
[void]$builder.AppendLine("OverTranslate includes or uses the following third-party software and resources.")
[void]$builder.AppendLine("The license and notice text below is downloaded directly from the official upstream repositories and packages.")
[void]$builder.AppendLine()

foreach ($item in $items) {
    [void]$builder.AppendLine($separator)
    [void]$builder.AppendLine($item.Name)
    [void]$builder.AppendLine($separator)
    [void]$builder.AppendLine("Version: $($item.Version)")
    [void]$builder.AppendLine("Project: $($item.Project)")
    [void]$builder.AppendLine("License: $($item.License)")
    if ($item.Note) {
        [void]$builder.AppendLine("Note: $($item.Note)")
    }
    [void]$builder.AppendLine()

    foreach ($file in $item.Files) {
        Write-Host "Downloading $($item.Name) $($file.Label)..."
        if ($file.Entry) {
            # The license ships inside the NuGet package, not as a file of its own.
            Add-Type -AssemblyName System.IO.Compression
            $bytes = (Invoke-WebRequest -Uri $file.Url -UseBasicParsing).Content
            $zip = New-Object System.IO.Compression.ZipArchive((New-Object System.IO.MemoryStream(, $bytes)))
            $reader = New-Object System.IO.StreamReader($zip.GetEntry($file.Entry).Open(), [System.Text.Encoding]::UTF8)
            $content = $reader.ReadToEnd()
            $reader.Dispose()
            $zip.Dispose()
        }
        else {
            $content = (Invoke-WebRequest -Uri $file.Url -UseBasicParsing).Content
        }
        if ($file.Until) {
            # The license is the comment block at the top of a source file, not the whole file.
            $end = $content.IndexOf($file.Until)
            if ($end -lt 0) { throw "$($file.Url) has no '$($file.Until)'." }
            $content = $content.Substring(0, $end + $file.Until.Length)
        }
        $content = $content -replace "`r?`n", "`r`n"

        [void]$builder.AppendLine("[$($file.Label)]")
        if ($file.Entry) {
            [void]$builder.AppendLine("Source: $($file.Url) ($($file.Entry))")
        }
        else {
            [void]$builder.AppendLine("Source: $($file.Url)")
        }
        [void]$builder.AppendLine()
        [void]$builder.Append($content.TrimEnd())
        [void]$builder.AppendLine()
        [void]$builder.AppendLine()
    }
}

$output = Join-Path $PSScriptRoot "THIRD-PARTY-NOTICES.txt"
$text = $builder.ToString() -replace "(?<!`r)`n", "`r`n"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($output, $text, $utf8NoBom)

Write-Host "Created: $output"
