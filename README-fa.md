<div align="center">

# llm.asm

**هوش مصنوعی در جاهایی که جایش نیست: سخت‌افزار خام (bare metal)، هایپروایزرهای Ring `-1` و eBPF در کرنل لینوکس.**  
*بدون libc. بدون هیچ وابستگی زمان اجرا. فقط چند ده کیلوبایت.*

[English](README.md) · **فارسی**

[پروژه‌ها](#پروژهها) · [پل Ollama](#پل-ollama-مخصوص-این-fork) · [بنچمارک‌ها](#بنچمارکها) · [شواهد](#شواهد) · [شروع سریع](#شروع-سریع) · [اکوسیستم](#اکوسیستم) · [مشارکت](#مشارکت) · [مجوز MIT](LICENSE)

</div>

---

## پروژه‌ها

| فاز | هدف | حجم | فناوری | نتیجهٔ اصلی |
|---|---|---:|---|---|
| [`01`](01-qwen3-inference/) | [`01-qwen3-inference/`](01-qwen3-inference/) · فایل ELF ایستای `Qwen3-0.6B` | **15.1 KB** (`15,064 B`) | NASM خالص x86-64 | `126.8 tok/s` (۴۰ نخ)، `+18%..+36%` سریع‌تر از `llama.cpp` روی CPU، تطابق `64/64` با PyTorch |
| [`02`](02-baremetal-os/) | [`02-baremetal-os/`](02-baremetal-os/) · سیستم‌عامل bare-metal قابل بوت | **27.2 KB** (`27,164 B`) | NASM خالص x86-64 | بوت در `74–94 ms`، `134.9 tok/s` روی KVM (۱۶ vCPU)، Proxmox با `0 GB` دیسک (`55.4 tok/s`) |
| [`03`](03-minigpt-train/) | [`03-minigpt-train/`](03-minigpt-train/) · آموزش‌دهندهٔ Mini-GPT + رابط ترمینالی | **33.9 KB** (`33,872 B`) | NASM خالص x86-64 | `27,662 tok/s`، کسینوس گرادیان `1.0000000000` در برابر PyTorch، رابط Braille در `80x24` |
| [`04`](04-ring1-kernel-surgeon/) | [`04-ring1-kernel-surgeon/`](04-ring1-kernel-surgeon/) · هایپروایزر SVM در Ring `-1` | **75.4 KB** (`75,424 B`) | NASM + C بدون libc | وصله‌کنندهٔ زندهٔ کرش کرنل با MiniCPM5-2B، `97.54%` pass@1 (`119/122`)، `0%` تصمیم خطرناک |
| [`05`](05-ebpf-jev/) | [`05-ebpf-jev/`](05-ebpf-jev/) · ماژول eBPF LSM برای لینوکس `6.12` | **21.3 KB** (`21,280 B`) | eBPF C + شبکهٔ RNN با INT8 | میانهٔ `5.65 µs` برای هر hook، `0` عدد اعشاری، تطابق `500/500` با `0-LSB`، تعویض اتمیک وزن‌ها در حین اجرا |
| [`06`](06-zero-app-os/) | [`06-zero-app-os/`](06-zero-app-os/) · سیستم‌عامل گذرای بدون اپلیکیشن | **113 KB** (`115,160 B`) | NASM خالص x86-64 | `0` اپلیکیشن، `0` خط C، `0 GB` دیسک؛ MiniCPM5-2B به‌صورت زنده بازی x86-64 می‌نویسد + PATCH برای `#PF` در Ring-0 در حدود ۰٫۳ ثانیه |

---

## پل Ollama (مخصوص این fork)

این fork پوشهٔ [`ollama-bridge/`](ollama-bridge/) را اضافه می‌کند: یک سرویس کوچک ASP.NET Core (‏.NET 11، C#) که سیستم‌عامل bare-metal فاز ۲ را به شکل یک **API HTTP سازگار با Ollama** در اختیار می‌گذارد. هر کلاینت Ollama (Open WebUI، Continue، `curl`، SDKهای Ollama و ...) می‌تواند از طریق پورت سریال COM1 ماشین مجازی، با Qwen3-0.6B که در یک VM بدون هیچ سیستم‌عاملی اجرا می‌شود گفتگو کند.

```text
Ollama client ──HTTP :11434──▶ ollama-bridge ──COM1 serial (named pipe / TCP)──▶ asm-llm OS (VMware / QEMU)
```

**چه چیزهایی اضافه یا تغییر داده شد:**

- **`ollama-bridge/`** (جدید، حدود ۷۰۰ خط C#):
  - `OllamaEndpoints.cs` - مسیرهای `GET /`، `/api/version`، `/api/tags`، `/api/ps`، `POST /api/show`، `/api/chat` و `/api/generate`. پاسخ استریمی (NDJSON، توکن به توکن) و غیراستریمی، `think`، `options.num_predict`، `done_reason` (`stop` / `length`) و فیلدهای زمان‌بندی Ollama (`prompt_eval_count`، `eval_count` و مدت‌زمان‌ها) که از خط آمار خروجی سیستم‌عامل خوانده می‌شوند.
  - `AsmLlmSession.cs` - REPL سیستم‌عامل (`asm-llm>`) را هدایت می‌کند: پس از اتصال یا خطا دوباره با prompt همگام می‌شود، بین `/think` و `/nothink` جابه‌جا می‌شود، هر خط را در تکه‌های ۸ بایتی تایپ می‌کند و منتظر echo می‌ماند تا FIFO شانزده‌بایتی UART هرگز سرریز نشود، و پاسخ‌هایی را که در `max_tokens` سیستم‌عامل قطع شده‌اند با `/more` ادامه می‌دهد.
  - **استفادهٔ مجدد از KV-cache:** پل به خاطر می‌سپارد KV-cache سیستم‌عامل کدام گفتگو را در خود دارد. در نوبت بعدی گفتگو فقط پیام جدید کاربر فرستاده می‌شود؛ تاریخچهٔ ناشناخته با `/clear` پاک شده و به‌صورت یک prompt یکپارچه دوباره ارسال می‌شود.
  - `SerialLink.cs` - لایهٔ انتقال: `pipe:NAME` (named pipe در VMware با مسیر `\\.\pipe\NAME`) یا `tcp:HOST:PORT` (سوکت سریال QEMU / Proxmox).
  - `Program.cs` - CORS (مانند `OLLAMA_ORIGINS`)، مجوز Private Network Access در Chrome، و پذیرش بدنهٔ JSON بدون هدر `Content-Type`، همان‌طور که Ollama می‌پذیرد.
  - درخواست‌ها یکی‌یکی پاسخ داده می‌شوند (سیستم‌عامل فقط یک REPL دارد). اگر VM خاموش باشد یا پاسخ ندهد، خطای `503` برگردانده می‌شود.
- **`02-baremetal-os/`** (تغییرات کوچک در کرنل):
  - `LINE_BUF_SIZE` از `1024` به `8192` بایت افزایش یافت (`os_constants.inc`) تا promptهای طولانی پل جا شوند.
  - کلید `Ctrl-K` (`EMBED_NL_KEY`، `0x0B`) در `console_readline` (`drivers.asm`) به‌عنوان خط جدید ذخیره می‌شود تا یک prompt چندخطی به شکل یک خط ورودی برسد.
  - `serial_try_getc` مقدار `0xFF` در LSR را به معنای «UART وجود ندارد» (باس شناور) در نظر می‌گیرد، تا وقتی VM پورت سریال ندارد (مثلاً در VMware) سیستم‌عامل دادهٔ بی‌معنی نخواند.
- **مخزن:** فایل `.gitignore` برای خروجی‌های Visual Studio / .NET، مدل‌ها و فایل‌های build، به‌همراه `.gitattributes`.

**اجرا:**

1. ایمیج سیستم‌عامل را دوباره بسازید تا تغییرات کرنل بالا را داشته باشد: `make os-iso MODEL=models/qwen3-0.6b-q8_0.asmbin` (به [02-baremetal-os/README.md](02-baremetal-os/README.md) مراجعه کنید).
2. به VM یک پورت سریال بدهید که پل به آن دسترسی داشته باشد:
   - **VMware:** یک Serial Port اضافه کنید ← *Use named pipe* با مسیر `\\.\pipe\asmllm`، گزینهٔ *This end is the server* و *The other end is an application*.
   - **QEMU:** `-serial tcp:127.0.0.1:4555,server=on,wait=off` و سپس `Bridge:Transport` را روی `tcp:127.0.0.1:4555` بگذارید.
3. پل را اجرا کنید (نیازمند .NET 11 SDK): `dotnet run --project ollama-bridge`. پل روی `http://127.0.0.1:11434` گوش می‌دهد، پس اگر Ollama واقعی در حال اجراست اول آن را متوقف کنید یا `Urls` را تغییر دهید.
4. هر کلاینت Ollama را به `http://127.0.0.1:11434` با مدل `qwen3:0.6b` وصل کنید:

```bash
curl http://127.0.0.1:11434/api/chat -d '{"model":"qwen3:0.6b","messages":[{"role":"user","content":"Hello!"}]}'
```

تنظیمات در فایل [`ollama-bridge/appsettings.json`](ollama-bridge/appsettings.json) و بخش `Bridge` قرار دارند: `Transport`، `ModelName`، `CorsOrigins`، `MaxLineBytes`، `EchoChunkBytes`، `MaxContinuations`، `RequestTimeoutSeconds`، `ConnectTimeoutSeconds`، `CommandAttemptSeconds`.

---

## بنچمارک‌ها

**دیکد `Qwen3-0.6B Q8_0` روی CPU** - AMD EPYC 7642 (۴۷ هستهٔ فعال، فقط CPU با `-ngl 0`، `.asmbin` نسخهٔ ۲ با `613.66 MiB` در برابر GGUF با `604.15 MiB`، `pp34 / tg64`، میانگین ۳ اجرا):

| نخ‌ها | `llm.asm` (`FAST_Q8=0`) | `llama.cpp` (`Q8_0`) | **`llm.asm` (`FAST_Q8=1`، 15.1 KB)** | **در برابر `llama.cpp`** | **سیستم‌عامل Bare-Metal روی KVM** |
|---:|---:|---:|---:|---:|---:|
| **1** | 7.18 tok/s | 16.63 tok/s | **20.70 tok/s** | **1.24x (+24.5%)** | **23.67 tok/s** |
| **4** | 28.12 tok/s | 51.08 tok/s | **69.24 tok/s** | **1.36x (+35.6%)** | **78.89 tok/s** |
| **8** | 53.09 tok/s | 80.79 tok/s | **103.64 tok/s** | **1.28x (+28.3%)** | **118.08 tok/s** |
| **16** | 77.50 tok/s | 103.03 tok/s | **121.86 tok/s** | **1.18x (+18.3%)** | **134.94 tok/s** |
| **24** | 91.88 tok/s | 104.11 tok/s | **123.72 tok/s** | **1.19x (+18.8%)** | **132.90 tok/s** |
| **32** | 96.63 tok/s | 103.82 tok/s | **122.51 tok/s** | **1.18x (+18.0%)** | **133.75 tok/s** |
| **40** | 98.50 tok/s | 105.08 tok/s | **125.86 tok/s** *(اوج 126.81)* | **1.20x (+19.8%)** | - |

<sub>حالت `FAST_Q8=1` از یک کرنل INT8xINT8 با AVX2+F16C (`vpmaddubsw`/`vpmaddwd`، مقیاس‌های بلوکی FP16 در `.asmbin` نسخهٔ ۲ از طریق `vcvtph2ps`)، KV-cache پیوسته با چیدمان head-major و GQA موازی استفاده می‌کند؛ سیستم‌عامل Bare-Metal به لطف نگاشت همانی با صفحه‌های بزرگ ۲ مگابایتی حدود ۱۰٪ دیگر سریع‌تر است (با خروجی بیت‌به‌بیت یکسان در همهٔ تعداد نخ‌ها).</sub>

---

## شواهد

<table>
<tr>
<td align="center" width="50%">
<img src="assets/baremetal-vga.png" alt="Bare-Metal Qwen3-0.6B OS VGA Console" width="480" />
<br />
<sub><b>فاز ۲:</b> QEMU KVM · AMD EPYC 7642 (۱۶ vCPU)</sub>
</td>
<td align="center" width="50%">
<img src="assets/proxmox-vm250-vga.png" alt="Proxmox VE VM 0 GB Disk Intel Xeon VGA Console" width="480" />
<br />
<sub><b>فاز ۲:</b> Proxmox VE · Intel Xeon E5-2670 v3 (دیسک 0 GB)</sub>
</td>
</tr>
</table>

<details>
<summary><b>فاز ۳: رابط ترمینالی زندهٔ Braille در 80x24 با UTF-8 (<code>build/asm-gpt-train</code>، تماماً اسمبلی)</b></summary>

```text
╭──────────────────────────────────────────────────────────────────────────────╮
│ asm-gpt-train │ 100% Pure x86-64 Assembly (Zero libc, AVX2+FMA)              │
│ L=6 D=192 H=6 FF=512 V=65 │ params=2681664 │ B=16 T=128 │ threads=20         │
├──────────────────────────────────────────────────────────────────────────────┤
│ Loss Curve (0..400)    ⣿⣿⣿ train   ◆ val    best_val=1.8399                  │
│ 4.34 ┤◆   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·  │
│      │⡇                                                                      │
│ 3.61 ┤⢱   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·  │
│      │ ⢱                                                                     │
│ 2.87 ┤· ⠣⣀·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·  │
│      │    ⠑⠢⠤⣀◆                                                              │
│ 2.14 ┤·   ·   ·⠉⠉⠑⠒⠒⠢⠤⠤◆⠤⣀⣀⣀⡀⣀⣀◆  ·   · ◆ ·   ·   ·   ·   ·   ·   ·   ·   ·  │
│      │                      ⠈  ⠉⠉⠉⠊⠉⠊⠒⠊⠒⠊⠒⠔⠒⠢⠤⠤⠔⠢◆⠤⠤⠤⢄⣀⣀⢄◆⣀⣀⣀⣀⡀⣀⣀⢀◆⡀ ⡀⢀   ⣀◆ │
│ 1.40 ┤·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ·   ⠈  ⠁⠁⠈⠉⠈⠁⠉⠉⠉·⠈ │
│      └step 0 ───────────────────────── 200 ────────────────────────── 400    │
├──────────────────────────────────────────────────────────────────────────────┤
│ Step 400/400 [████████████████████████████] 100% │ elapsed 35.2s             │
│ loss=1.6604  val=1.8399  best=1.8399  gnorm=0.53  lr=0.000200  25470 tok/s   │
├─ Live Sample (step 400) ─────────────────────────────────────────────────────┤
│ ROMEO:                                                                       │
│ Nay, to lond, in if as my kears, some with death.                            │
│                                                                              │
│ DUKE VINCENTIO:                                                              │
╰──────────────────────────────────────────────────────────────────────────────╯
```

</details>

---

## شروع سریع

```bash
git clone https://github.com/alesha-pro/llm.asm.git && cd llm.asm
make all   # Builds Phase 1 (asm-llm, test_math), Phase 2 (asm-llm-os.elf), Phase 3 (asm-gpt-train)
```

- **۰۱ · استنتاج Qwen3 (`15.1 KB`):** `python3 scripts/export_weights.py --model-dir models/qwen3-0.6b-bf16 --out models/qwen3-0.6b-q8_0.asmbin --scale-dtype fp16 && ./build/asm-llm -m models/qwen3-0.6b-q8_0.asmbin --chat -t 16` ← [01-qwen3-inference/README.md](01-qwen3-inference/README.md)
- **۰۲ · سیستم‌عامل Bare-Metal (`27.2 KB`):** `make os-run MODEL=models/qwen3-0.6b-q8_0.asmbin SMP=16` *(یا `make os-iso` برای ISO با BIOS+UEFI)* ← [02-baremetal-os/README.md](02-baremetal-os/README.md)
  - **بوت از USB:** هیچ ISO آماده‌ای برای دانلود وجود ندارد؛ آن را با `make os-iso MODEL=models/qwen3-0.6b-q8_0.asmbin` بسازید (به بسته‌های `grub-pc-bin`، `grub-efi-amd64-bin`، `mtools` و `xorriso` که در README فاز ۰۲ آمده نیاز دارد). خروجی یک ISO هیبرید BIOS+UEFI در `build/asm-llm-os.iso` (حدود ۶۶۱ مگابایت) است؛ این فایل را روی فلش USB بنویسید (مثلاً با `dd`، Rufus یا balenaEtcher) و سیستم را از USB بوت کنید. مراحل کامل: `02-baremetal-os/README.md`، گزینهٔ B.
- **۰۳ · آموزش‌دهندهٔ Mini-GPT (`33.9 KB`):** `./build/asm-gpt-train --data data/tinyshakespeare.txt --steps 400 --seq 128 -t 16 --save checkpoints/shakespeare.ckpt` ← [03-minigpt-train/README.md](03-minigpt-train/README.md)
- **۰۴ · جراح کرنل در Ring `-1` (`75.4 KB`):** `cd 04-ring1-kernel-surgeon && make hv && python3 verifier/kvm_verifier.py --selftest` ← [04-ring1-kernel-surgeon/README.md](04-ring1-kernel-surgeon/README.md)
- **۰۵ · eBPF LSM برای لینوکس `6.12` (`21.3 KB`):** `cd 05-ebpf-jev && bash testbed/build.sh && testbed/run_vm.sh verify` ← [05-ebpf-jev/README.md](05-ebpf-jev/README.md)
- **۰۶ · سیستم‌عامل گذرای بدون اپلیکیشن (`113 KB`، NASM خالص):** `cd 06-zero-app-os && make && make iso` *(وزن‌ها و ISO آمادهٔ بوت در [Hugging Face](https://huggingface.co/alesha-pro/I-Deleted-Linux-ZeroApp-2B))* ← [06-zero-app-os/README.md](06-zero-app-os/README.md)

<details>
<summary><b>نیازمندی‌های سیستم، ساختار مخزن و خلاصهٔ راستی‌آزمایی</b></summary>

- **نیازمندی‌ها:** پردازندهٔ x86-64 با **AVX2 + FMA + F16C** (فازهای ۱ و ۲ با `AVX1=1` برای پردازنده‌هایی که فقط AVX + SSE4.1 دارند هم build می‌شوند، مثل Sandy / Ivy Bridge: [جزئیات](01-qwen3-inference/README.md#avx1-build-for-sandy-bridge--ivy-bridge-avx11)؛ دستور `make BUILD=build-sse2 SSE2=1 os` سیستم‌عامل bare-metal را برای هر پردازندهٔ x86-64 فقط با SSE2 می‌سازد و با `scripts/check_isa.py --profile sse2` بررسی می‌شود)، `nasm` و `binutils` گنو (`ld`، `objcopy`). ISOهای فاز ۲ از `grub-mkrescue` (`grub-pc-bin`، `grub-efi-amd64-bin`، `mtools`، `xorriso`) و `qemu-system-x86_64` (KVM) استفاده می‌کنند. فاز ۴ به AMD SVM + NPT (`nested=1`) و هدرهای کرنل نیاز دارد؛ فاز ۵ برای لینوکس `6.12` (`CONFIG_BPF_LSM=y`) است. Python (`numpy` و به‌صورت اختیاری `torch`/`transformers`) فقط برای خروجی گرفتن آفلاین از وزن‌ها و ابزارهای مرجع استفاده می‌شود. پل Ollama به .NET 11 SDK نیاز دارد.
- **نقشهٔ مخزن:** [`shared/`](shared/) (هستهٔ مشترک NASM با ۳٬۸۵۷ خط که در فازهای ۱ تا ۳ استفاده می‌شود)، [`01-qwen3-inference/`](01-qwen3-inference/)، [`02-baremetal-os/`](02-baremetal-os/)، [`03-minigpt-train/`](03-minigpt-train/)، [`04-ring1-kernel-surgeon/`](04-ring1-kernel-surgeon/)، [`05-ebpf-jev/`](05-ebpf-jev/)، [`06-zero-app-os/`](06-zero-app-os/)، [`ollama-bridge/`](ollama-bridge/) (API HTTP سازگار با Ollama برای فاز ۲، به زبان C#)، [`scripts/`](scripts/)، [`assets/`](assets/)، [`Makefile`](Makefile).
- **نکات برجستهٔ راستی‌آزمایی:**
  - **فاز ۱:** `FAST_Q8=1` با `Qwen3-0.6B` در PyTorch FP32 مطابقت دارد (`cosine = 0.9996517`، `64/64` توکن greedy دقیقاً یکسان؛ `FAST_Q8=0` در برابر Q8_0 پایتون به `1.000000000` می‌رسد) و در `1T..40T` قطعی (deterministic) است.
  - **فاز ۲:** ۱۰۰٪ توکن‌به‌توکن و بایت‌به‌بایت با فاز ۱ یکسان، در `1..32` vCPU روی KVM (`134.9 tok/s` با ۱۶ vCPU) و روی Proxmox VE واقعی (`55.4 tok/s`، دیسک `0 GB`).
  - **فاز ۳:** حداقل کسینوس `1.0000000000` (بدترین بیشینهٔ اختلاف `3.35e-8`) در همهٔ ۲۱ تانسور گرادیان در برابر PyTorch روی CPU؛ AdamW در ۱۰ گام با `max_loss_diff = 4.77e-7`؛ `val_loss 4.19 -> 1.51` در ۴ دقیقه.
  - **فاز ۴:** GRPO روی MiniCPM5-2B به `97.54%` pass@1 می‌رسد (`119/122` سناریوی دیده‌نشده در برابر `16.39%` مدل پایه، `0%` ادامهٔ خطرناک) و وصله‌کردن زندهٔ `#PF`/`#DE`/`#UD` در Ring `-1` روی ۲۴ هستهٔ LAPIC.
  - **فاز ۵:** عبور از verifier eBPF لینوکس `6.12.118` (`74` / `5,775` / `6,035` / `21,457` دستور از سقف ۱ میلیون، `0` عدد اعشاری، `0` tail call)، تطابق `500/500` با `0-LSB`، `0` رد اشتباه در ۱٬۰۰۰ مورد روی ۳٬۸۴۰ گردش‌کار دیده‌نشده (`75%` recall در دروازهٔ سخت‌گیرانه، F1 برابر `0.947` برای تشخیص گریز) و تعویض اتمیک زنده.
  - **فاز ۶:** `115,160 B` (`113 KB`) تماماً NASM دست‌نویس (`19,138` خط، `0` خط C، `0` بار `gcc`)، `+11.6%` سریع‌تر از `GCC -O3` در prefill (`277.6` در برابر `248.7 tok/s`) و `+9.6%` در decode (`37.6` در برابر `34.3 tok/s`) با خروجی بایت‌به‌بایت یکسان، Prefix KV-Cache روی bare-metal با `142.8x` شتاب (`13.3s -> 93 ms`)، `90.0%` در `PATCH@1` جراحی نسخهٔ `v2.1`، و Flappy Bird / Tetris / Arkanoid زنده و 0-shot روی یک VM بدون دیسک Proxmox با Xeon سال ۲۰۱۴.

</details>

---

## اکوسیستم

**ساخته‌شده بر پایهٔ `llm.asm`:**
- [`ringzero`](https://github.com/tcsenpai/ringzero) - سیستم‌عامل Limine با Rust و `no_std` که موتور `llm.asm` را در ring 0 اجرا می‌کند.
- [`jpr5/llm.asm`](https://github.com/jpr5/llm.asm) - پورت AArch64 لینوکس از فاز ۰۱ با اسمبلی خالص A64 (AWS Graviton، Apple silicon) که در حالت دقیق خود بایت‌به‌بایت با موتور x86 یکسان است، به‌همراه یک front end HTTP و ایمیج‌های کانتینر amd64/arm64.

آیا یک پورت خارجی، binding زبانی یا سیستم‌عامل مبتنی بر `llm.asm` می‌سازید؟ آن را در مخزن خودتان نگه دارید و با لینک آن یک issue یا PR باز کنید تا اینجا فهرستش کنیم.

## مشارکت

شاخهٔ `main` را کاملاً روی اسمبلی x86-64 بدون اضافات، سیستم‌عامل‌های bare-metal، هایپروایزرها و یادگیری ماشین درون کرنل با راستی‌آزمایی عددی دقیق متمرکز نگه می‌داریم. پیش از باز کردن PR فایل [`CONTRIBUTING.md`](CONTRIBUTING.md) را بخوانید.

**مجوز:** [MIT](LICENSE)
