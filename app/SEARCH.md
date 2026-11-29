# Search

Open the magnifying-glass tab in Iris's quick bar and start typing. Iris automatically indexes available local disks and connected USB drives; no folder selection is required. **Settings → Search** shows the detected drives and indexing status.

The notch smoothly grows taller when you enter a query so several results fit at once. Clearing the query or leaving Search restores its usual size. Filename results become searchable progressively during the first scan. A newly connected drive is detected automatically; files from an unavailable drive are removed from the current search scope.

Filename results appear as you type. Use the mouse wheel to scroll, Up/Down to select, and Enter to open a file. Ctrl+Enter or the folder button reveals it in Explorer. Executables, shortcuts and other unsupported file types are revealed in Explorer rather than launched.

Filename matching ignores accents and apostrophes: **Pokemon** matches **Pokémon**, **cafe** matches **Café**, and **assassins** matches **Assassin’s**. This also handles combining accents and common straight/curly apostrophe variants without changing the actual filenames.

Background index updates retain the complete result list until refreshed results are ready. They preserve the visible scroll anchor and selected file instead of flashing a filename-only intermediate list. Unchanged results do not restart animations, and repeated searches reuse the existing text embedding.

## Find pictures by their content

In **Settings → Search**, choose **Download search model**. This is a one-time download of approximately 608 MB from the pinned Xenova CLIP model repository on Hugging Face. The download is verified with SHA-256 and enables local image search. No account, API key or paid cloud service is required. Model files are separate from the installer and portable package.

Iris analyzes supported images on the detected local drives and keeps a local index. Image analysis waits for at least seven seconds without keyboard or mouse input and pauses between images when a game is detected or a fullscreen app is active. A single in-flight image can finish. Filename indexing and change detection continue independently of this pause. Inference uses the CPU with a bounded worker pool; it does not use your game's GPU. Loading the model on the first query takes longer than subsequent queries.

Try a descriptive term such as **PlayStation**, **a cat**, or **a red car**. Results can include files whose names do not contain those words. English phrases usually work best with this CLIP model. Similarity is approximate: a high-ranked result is not a guaranteed object identification. This is image-content search, not document-content search or OCR.

Your images and query text stay on this PC. The model worker has no networking code. The network is used only when you explicitly download or verify/download missing model files. Search metadata, embeddings and model files are kept inside your Iris data folder's `Search` directory. The worker loads one model at a time. Iris closes it after 30 seconds without inference.

## Scope and limitations

- Available local drives with drive letters are detected automatically, including ready USB disks. Network mappings, optical drives and unavailable or locked drives are not scanned. Windows access permissions still apply; Iris does not request administrator privileges to bypass them.
- There is no 100,000-file cutoff. Iris keeps the index on disk and reads it in small batches. The initial scan can take time on large disks; new entries appear progressively. The first start after upgrading from 1.1.4 imports the previous index and its image analysis while retaining the old cache file for rollback.
- Filesystem notifications update changed, created and deleted entries directly in the index. A full refresh runs at startup, after drive changes, after a lost notification buffer or when you explicitly request it.
- Offline/cloud-only files and reparse points are skipped to avoid unexpected cloud downloads and recursive links. Protected or inaccessible locations are skipped and reported in the indexing status.
- Image analysis supports formats the Windows image decoder can open, including ordinary JPEG, PNG, BMP and TIFF. WebP availability depends on Windows decoding support. Files larger than 64 MB or 40 megapixels are skipped. Not every image format or orientation can be decoded.
- Local image inference requires compatible Windows Machine Learning support (Windows 10 1809 or newer). If the model cannot run, filename search remains available and Iris reports the issue.
- Iris opens files only when you click a result or press Enter. Indexing, typing and downloading a model do not open files in other programs.

## Model and implementation sources

- OpenAI CLIP: https://github.com/openai/CLIP — MIT license, image/text embedding model and tokenizer design.
- ONNX conversion: https://huggingface.co/Xenova/clip-vit-base-patch32/tree/6b7c523703ae26e39be4b03774966f8571c7f523 — MIT license metadata; revision pinned in `SearchModels`.
- Windows ML: https://learn.microsoft.com/en-us/windows/ai/windows-ml/get-started-desktop — built-in local inference runtime.

CLIP source license: Copyright (c) 2021 OpenAI. Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions: The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software. THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
