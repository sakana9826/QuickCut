#!/usr/bin/env bash
# 生成 QuickCut 自测用样例视频（H.264 / H.265 / MOV / MKV / 无音轨 / VFR / 长视频）
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/testdata/media"
LONG="$ROOT/testdata/long"
BAD="$ROOT/testdata/bad"
mkdir -p "$OUT" "$LONG" "$BAD"

FFMPEG="${FFMPEG:-ffmpeg}"
common=(-hide_banner -loglevel error -y)

# 1) H.264 30fps + AAC，GOP=2s (60 帧)，12s
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=1280x720:rate=30:duration=12" \
  -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=12" \
  -c:v libx264 -preset veryfast -crf 26 -pix_fmt yuv420p -g 60 -keyint_min 60 -sc_threshold 0 \
  -c:a aac -b:a 128k -shortest -movflags +faststart "$OUT/1_重庆旅游.mp4"

# 2) H.265/HEVC 25fps + AAC，GOP=2s (50 帧)，10s
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=1280x720:rate=25:duration=10" \
  -f lavfi -i "sine=frequency=523:sample_rate=48000:duration=10" \
  -c:v libx265 -preset veryfast -crf 30 -pix_fmt yuv420p -tag:v hvc1 \
  -x265-params "log-level=error:keyint=50:min-keyint=50:scenecut=0" \
  -c:a aac -b:a 128k -shortest -movflags +faststart "$OUT/2_葛仙村.mp4"

# 3) MOV 容器 H.264 + AAC，30fps，8s
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "smptebars=size=1280x720:rate=30:duration=8" \
  -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=8" \
  -c:v libx264 -preset veryfast -crf 24 -pix_fmt yuv420p -g 30 -keyint_min 30 -sc_threshold 0 \
  -c:a aac -b:a 128k -shortest "$OUT/3_山城步道.mov"

# 4) MKV 容器 H.264 + AAC，24fps，9s
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=1280x720:rate=24:duration=9" \
  -f lavfi -i "sine=frequency=392:sample_rate=48000:duration=9" \
  -c:v libx264 -preset veryfast -crf 28 -pix_fmt yuv420p -g 48 -keyint_min 48 -sc_threshold 0 \
  -c:a aac -b:a 128k -shortest "$OUT/10_夜景素材.mkv"

# 5) 无音轨 MP4 H.264，30fps，6s
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=1280x720:rate=30:duration=6" \
  -c:v libx264 -preset veryfast -crf 26 -pix_fmt yuv420p -g 30 -keyint_min 30 -sc_threshold 0 \
  -movflags +faststart "$OUT/4_无音轨.mp4"

# 6) 变帧率 VFR MP4：前 4s 30fps，中 8s 15fps，后 2s 60fps，共约 14s / 360 帧
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=960x540:rate=30:duration=12" \
  -f lavfi -i "sine=frequency=294:sample_rate=48000:duration=14.2" \
  -vf "setpts='if(lt(N,120),N/30/TB,if(lt(N,240),(4+(N-120)/15)/TB,(12+(N-240)/60)/TB))'" \
  -fps_mode vfr \
  -c:v libx264 -preset veryfast -crf 26 -pix_fmt yuv420p -g 30 -keyint_min 30 -sc_threshold 0 \
  -c:a aac -b:a 128k -shortest -movflags +faststart "$OUT/5_变帧率.mp4"

# 7) 长视频：120s，H.264 + AAC，960x540，30fps
"$FFMPEG" "${common[@]}" \
  -f lavfi -i "testsrc2=size=960x540:rate=30:duration=120" \
  -f lavfi -i "sine=frequency=262:sample_rate=48000:duration=120" \
  -c:v libx264 -preset ultrafast -crf 30 -pix_fmt yuv420p -g 60 -keyint_min 60 -sc_threshold 0 \
  -c:a aac -b:a 96k -shortest -movflags +faststart "$LONG/6_长视频.mp4"

# 8) 损坏文件（用于失败路径测试）
printf 'this is not a real mp4 file' > "$BAD/损坏视频.mp4"

echo "Generated media in $OUT, $LONG, $BAD"
