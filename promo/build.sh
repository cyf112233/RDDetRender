#!/usr/bin/env bash
# Builds the RDDetRender promo from one existing render output + ffmpeg only.
# The soundtrack is the footage's own audio (song + sfx), not a synthetic bed.
set -e
cd "$(dirname "$0")"

FF="/c/Users/Administrator/rd-detrender/tools/ffmpeg/ffmpeg.exe"
BOLD="C\\:/Windows/Fonts/msyhbd.ttc"
REG="C\\:/Windows/Fonts/msyh.ttc"
MONO="C\\:/Windows/Fonts/consola.ttf"
A="/c/Users/Administrator/Documents/Rhythm Doctor/DetRender/level_20261129_164952/out.mp4"
OUT="/c/Users/Administrator/Documents/RDDetRender-promo-1080p60.mp4"
BASE="-hide_banner -loglevel error -y"

# ---------------------------------------------------------------- soundtrack (32 s, from the footage)
# Song runs 55 -> 87 s. The B-roll below is 60-74 of the same take, so what you hear is what you see.
"$FF" $BASE -ss 55 -t 32 -i "$A" -vn \
  -af "afade=t=in:st=0:d=1.2,afade=t=out:st=30.0:d=2.0,volume=0.85" \
  -c:a pcm_s16le song.wav

# ---------------------------------------------------------------- 1. title card (5 s)
"$FF" $BASE -f lavfi -i "color=c=0x0B0D12:s=1920x1080:d=5:r=60" -vf "\
drawbox=x=860:y=348:w=200:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='RD DetRender':fontcolor=0xF2F3F5:fontsize=118:x=(w-text_w)/2:y=386,\
drawtext=fontfile='$REG':text='Rhythm Doctor 关卡编辑器 · 确定性离线渲染':fontcolor=0x9AA3AF:fontsize=40:x=(w-text_w)/2:y=556,\
drawtext=fontfile='$REG':text='60 / 120 / 240 fps · MP4 · 音画同源':fontcolor=0x5C6470:fontsize=28:x=(w-text_w)/2:y=930,\
fade=t=in:st=0:d=0.6" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s1.mp4

# ---------------------------------------------------------------- 2. footage 60-67 s (7 s)
"$FF" $BASE -ss 60 -t 7 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
drawbox=x=0:y=800:w=1920:h=280:color=0x0B0D12@0.78:t=fill,\
drawbox=x=96:y=872:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='逐帧确定性':fontcolor=0xFFFFFF:fontsize=58:x=96:y=908,\
drawtext=fontfile='$REG':text='第 N 帧就是第 N 帧，时钟重定向后卡顿不会让画面漂移':fontcolor=0xC7CCD3:fontsize=30:x=96:y=996" \
  -t 7 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s2.mp4

# ---------------------------------------------------------------- 3. footage 67-74 s, punch-in (7 s)
"$FF" $BASE -ss 67 -t 7 -i "$A" -vf "\
crop=1886:1061:113:60,scale=1920:1080,fps=60,\
drawbox=x=0:y=800:w=1920:h=280:color=0x0B0D12@0.78:t=fill,\
drawbox=x=96:y=872:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='音效不是录的':fontcolor=0xFFFFFF:fontsize=58:x=96:y=908,\
drawtext=fontfile='$REG':text='每个 cue 记录调度时刻，渲完按帧号重建音轨':fontcolor=0xC7CCD3:fontsize=30:x=96:y=996" \
  -t 7 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s3.mp4

# ---------------------------------------------------------------- 4. features, cutaway backdrop (7 s)
"$FF" $BASE -ss 103 -t 7 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
eq=brightness=-0.30:saturation=0.55,\
drawbox=x=0:y=0:w=1920:h=1080:color=0x0B0D12@0.62:t=fill,\
drawbox=x=150:y=210:w=1010:h=500:color=0x0B0D12@0.90:t=fill,\
drawbox=x=222:y=286:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='它做什么':fontcolor=0xFFFFFF:fontsize=48:x=222:y=316,\
drawbox=x=224:y=426:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='锁步抓帧，30 到 240 fps 输出 MP4':fontcolor=0xE3E6EA:fontsize=34:x=264:y=412,\
drawbox=x=224:y=506:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='关卡音效、内置音效、hold 循环一起混':fontcolor=0xE3E6EA:fontsize=34:x=264:y=492,\
drawbox=x=224:y=586:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='独立面板与本地 HTTP 桥都能驱动':fontcolor=0xE3E6EA:fontsize=34:x=264:y=572" \
  -t 7 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s4.mp4

# ---------------------------------------------------------------- 5. end card (6 s)
"$FF" $BASE -f lavfi -i "color=c=0x0B0D12:s=1920x1080:d=6:r=60" -vf "\
drawtext=fontfile='$REG':text='安装':fontcolor=0x5C6470:fontsize=26:x=(w-text_w)/2:y=318,\
drawtext=fontfile='$MONO':textfile='cmd.txt':fontcolor=0xE3E6EA:fontsize=28:x=(w-text_w)/2:y=380,\
drawtext=fontfile='$REG':text='github.com/cyf112233/RDDetRender':fontcolor=0x9AA3AF:fontsize=30:x=(w-text_w)/2:y=470,\
drawtext=fontfile='$REG':text='MIT · 单文件 MP4 · 无需 BepInEx':fontcolor=0x4E5661:fontsize=24:x=(w-text_w)/2:y=600,\
fade=t=out:st=5.4:d=0.6" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s5.mp4

# ---------------------------------------------------------------- concat + mux
printf "file 's1.mp4'\nfile 's2.mp4'\nfile 's3.mp4'\nfile 's4.mp4'\nfile 's5.mp4'\n" > list.txt
"$FF" $BASE -f concat -safe 0 -i list.txt -i song.wav \
  -map 0:v -map 1:a -c:v copy -c:a aac -b:a 192k -shortest -movflags +faststart "$OUT"

# thumbnail
"$FF" $BASE -ss 1.2 -i "$OUT" -frames:v 1 poster.jpg

ls -l "$OUT" poster.jpg | awk '{print $5, $9}'
