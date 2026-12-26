// import { fileURLToPath } from "node:url";
import { execFileSync } from "node:child_process";
import fs from "fs-extra";
import path from "node:path";
import download from "download";
import { SingleBar } from "cli-progress";
import JSZip from "jszip";

const BIN_DIR = "packages/app/resources/bin";

async function unzip(zipFile, destination) {
  const zip = new JSZip();
  const data = await zip.loadAsync(fs.readFileSync(zipFile));
  await Promise.all(
    Object.keys(data.files).map(async (filename) => {
      const file = data.files[filename];
      if (!file.dir) {
        const content = await file.async("nodebuffer");
        const filePath = path.join(destination, filename);
        fs.ensureDirSync(path.dirname(filePath));
        fs.writeFileSync(filePath, content);
        if (process.platform === "linux" || process.platform === "darwin") {
          fs.chmodSync(filePath, 0o755);
        }
      }
    }),
  );
  console.log("解压成功");
}

async function downloadFile(url, desc, options = {}) {
  // 仓库设为私有后，Release 附件需要鉴权：仅对本仓库的地址附加令牌，避免把令牌发给第三方主机
  const isOwnRepo =
    url.startsWith(`https://github.com/${BILIREC_REPO}/`) ||
    url.startsWith(`https://api.github.com/repos/${BILIREC_REPO}/`);
  if (isOwnRepo && BILIREC_TOKEN) {
    options = {
      ...options,
      headers: { ...(options.headers || {}), authorization: `Bearer ${BILIREC_TOKEN}` },
    };
  }
  const downloader = download(url, desc, options);
  const progressBar = new SingleBar({
    format: "下载进度 |{bar}| {percentage}% | ETA: {eta}s",
    barCompleteChar: "\u2588",
    hideCursor: true,
  });
  progressBar.start(100, 0);

  downloader.on("downloadProgress", (progress) => {
    progressBar.update(progress.percent * 100);
  });
  downloader.on("error", (err) => {
    console.error(err);
  });
  downloader.on("end", () => {
    console.log("\n下载成功");
  });
  await downloader;
  progressBar.stop();
}

/**
 * 下载 mesio 工具
 */
async function downloadMesio() {
  // https://github.com/hua0512/rust-srec
  const version = "mesio-v0.9.0";
  const mesioAssets = {
    "win32-x64": "mesio-x86_64-pc-windows-msvc.exe",
    "darwin-arm64": "mesio-aarch64-apple-darwin",
    "darwin-x64": "mesio-x86_64-apple-darwin",
    "linux-arm64": "mesio-aarch64-unknown-linux-musl",
    "linux-x64": "mesio-x86_64-unknown-linux-musl",
  };
  const target = `${process.platform}-${process.arch}`;
  const assetName = mesioAssets[target];

  if (!assetName) {
    throw new Error(`mesio ${version} 暂不支持平台: ${target}`);
  }

  const mesioUrl = `https://github.com/hua0512/rust-srec/releases/download/${version}/${assetName}`;
  await downloadFile(mesioUrl, BIN_DIR, {
    filename: process.platform === "win32" ? "mesio.exe" : "mesio",
  });
  // 添加执行权限
  if (process.platform === "linux" || process.platform === "darwin") {
    fs.chmodSync(path.join(BIN_DIR, "mesio"), 0o755);
  }
}

/**
 * 下载 BililiveRecorder 工具
 * 原 renmu123/BililiveRecorder（定制 v3.4.0，带 downloader 子命令）已下线；
 * 官方上游 BililiveRecorder/BililiveRecorder v2.x 没有 downloader 子命令。
 * 因此改为从本仓库的 Release 下载：由 .github/workflows/build-recorder.yml
 * 从 vendor/bililive-recorder（官方 v2.20.0 + downloader 补丁）构建的全平台产物。
 * 可通过环境变量 BILIREC_REPO / BILIREC_VERSION 覆盖。
 * 若仓库为私有，需提供令牌用于下载本仓库 Release 附件：
 *   BILIREC_TOKEN（优先）或 GITHUB_TOKEN / GH_TOKEN（Actions 自动提供 secrets.GITHUB_TOKEN）。
 */
const BILIREC_REPO = process.env.BILIREC_REPO || "notgp2engine/biliLive-tools";
const BILIREC_VERSION = process.env.BILIREC_VERSION || "recorder-v2.20.0-dl1";
const BILIREC_TOKEN = process.env.BILIREC_TOKEN || process.env.GITHUB_TOKEN || process.env.GH_TOKEN || "";

async function downloadBililiveRecorder() {
  const version = BILIREC_VERSION;
  const platforms = {
    win32: "win",
    darwin: "osx",
  };
  const platform = platforms[process.platform] ?? process.platform;
  const arch = process.arch;
  const filename = `BililiveRecorder-CLI-${platform}-${arch}.zip`;
  const url = `https://github.com/${BILIREC_REPO}/releases/download/${version}/${filename}`;

  await downloadFile(url, ".");
  await unzip(filename, BIN_DIR);

  // 添加执行权限
  if (process.platform === "linux" || process.platform === "darwin") {
    fs.chmodSync(path.join(BIN_DIR, "BililiveRecorder.Cli"), 0o755);
  }
}

/**
 * 下载 audiowaveform 工具
 */
async function downloadAudioWaveform() {
  const version = "1.10.2";
  // https://github.com/bbc/audiowaveform
  const platforms = {
    win32: "win64",
    darwin: "macos",
    linux: "linux",
  };
  const archs = {
    x64: "amd64",
    arm64: "arm64",
  };
  const platform = platforms[process.platform] ?? process.platform;
  const arch = archs[process.arch] ?? process.arch;
  const baseUrl = `https://github.com/bbc/audiowaveform/releases/download/${version}`;
  let audioWaveformUrl = "";

  if (platform === "win64") {
    const filename = `audiowaveform-${version}-${platform}.zip`;
    audioWaveformUrl = `${baseUrl}/${filename}`;
    await downloadFile(audioWaveformUrl, ".");
    await unzip(filename, BIN_DIR);
  } else if (platform === "macos") {
    console.error("macOS 平台暂不支持 audiowaveform 下载，请手动安装");
    return;
  } else if (platform === "linux") {
    console.warn("下载的是debian12版本");
    const filename = `audiowaveform_${version}-1-12_${arch}`;
    audioWaveformUrl = `${baseUrl}/${filename}.deb`;
    await downloadFile(audioWaveformUrl, BIN_DIR, {
      filename: "audiowaveform.deb",
    });
    fs.chmodSync(path.join(BIN_DIR, "audiowaveform.deb"), 0o755);
  }
}

/**
 * 下载 DanmakuFactory 工具
 * 原 renmu123/DanmakuFactory 已下线，改用上游 hihkm/DanmakuFactory 的 dev 预编译包
 * 注意：上游为开源原版，与作者定制的 v2.1.2 可能存在参数/特性差异
 */
async function downloadDanmakuFactory() {
  const platformMap = {
    win32: "windows",
    darwin: "macosx",
    linux: "linux",
  };
  const platform = platformMap[process.platform];
  // Windows 资产用 x64/arm64，Linux/macOS 用 x86_64/arm64
  const arch =
    process.platform === "win32"
      ? process.arch
      : { x64: "x86_64", arm64: "arm64" }[process.arch];
  if (!platform || !arch) {
    throw new Error(`DanmakuFactory 暂不支持平台: ${process.platform}-${process.arch}`);
  }

  const isZip = process.platform === "win32";
  const ext = isZip ? "zip" : "tar.gz";
  const filename = `DanmakuFactory-dev-${platform}-${arch}-CLI.${ext}`;
  const url = `https://github.com/hihkm/DanmakuFactory/releases/download/dev/${filename}`;

  await downloadFile(url, ".");
  fs.ensureDirSync(BIN_DIR);
  if (isZip) {
    await unzip(filename, BIN_DIR);
  } else {
    execFileSync("tar", ["-xzf", filename, "-C", BIN_DIR], { stdio: "inherit" });
  }

  if (process.platform === "linux" || process.platform === "darwin") {
    fs.chmodSync(path.join(BIN_DIR, "DanmakuFactory"), 0o755);
  }
}

/**
 * 下载基础二进制文件（ffmpeg + ffprobe）
 * 原 renmu123/biliLive-tools 的 ${platform}-${arch}-2.5.0.zip 已随删库下线，
 * 改用 yt-dlp/FFmpeg-Builds 的 GPL 全编码器静态构建（含 libx264/x265/SVT-AV1/QSV/NVEnc）
 */
async function downloadBaseBinary() {
  const platform = process.platform;
  const arch = process.arch;
  const target = `${platform}-${arch}`;

  fs.ensureDirSync(BIN_DIR);

  if (platform === "linux") {
    const suffixMap = { x64: "linux64", arm64: "linuxarm64" };
    const suffix = suffixMap[arch];
    if (!suffix) throw new Error(`基础二进制包暂不支持平台: ${target}`);
    const pkg = `ffmpeg-master-latest-${suffix}-gpl`;
    const filename = `${pkg}.tar.xz`;
    const url = `https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/${filename}`;
    console.log(`下载 ${url}`);
    await downloadFile(url, ".", { filename });
    execFileSync(
      "tar",
      ["-xJf", filename, "-C", BIN_DIR, "--strip-components=2",
        `${pkg}/bin/ffmpeg`, `${pkg}/bin/ffprobe`],
      { stdio: "inherit" },
    );
    fs.removeSync(filename);
  } else if (platform === "win32") {
    const suffixMap = { x64: "win64", arm64: "winarm64" };
    const suffix = suffixMap[arch];
    if (!suffix) throw new Error(`基础二进制包暂不支持平台: ${target}`);
    const pkg = `ffmpeg-master-latest-${suffix}-gpl`;
    const filename = `${pkg}.zip`;
    const url = `https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/${filename}`;
    console.log(`下载 ${url}`);
    await downloadFile(url, ".", { filename });
    const zip = await JSZip.loadAsync(fs.readFileSync(filename));
    for (const name of ["ffmpeg.exe", "ffprobe.exe"]) {
      const entry = zip.file(`${pkg}/bin/${name}`) ?? zip.file(`bin/${name}`);
      if (!entry) throw new Error(`压缩包缺少文件: ${name}`);
      fs.writeFileSync(path.join(BIN_DIR, name), await entry.async("nodebuffer"));
    }
    fs.removeSync(filename);
  } else {
    throw new Error(
      `原基础二进制包已下线，macOS 请手动安装 ffmpeg/ffprobe 并放入 ${BIN_DIR}（平台: ${target}）`,
    );
  }
}

async function downloadBin() {
  await downloadBaseBinary();
  await downloadMesio();
  await downloadBililiveRecorder();
  await downloadAudioWaveform();
  await downloadDanmakuFactory();
}

downloadBin();
