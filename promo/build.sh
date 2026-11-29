#!/usr/bin/env bash
# Builds the RDDetRender promo (beginner-friendly, ~57 s) from one render output + ffmpeg only.
# The soundtrack is that output's own audio, so the sfx stay on the beat.
set -e
cd "$(dirname "$0")"

FF="/c/Users/Administrator/rd-detrender/tools/ffmpeg/ffmpeg.exe"
BOLD="C\\:/Windows/Fonts/msyhbd.ttc"
REG="C\\:/Windows/Fonts/msyh.ttc"
MONO="C\\:/Windows/Fonts/consola.ttf"
A="/c/Users/Administrator/Documents/Rhythm Doctor/DetRender/level_20261129_164952/out.mp4"
OUT="/c/Users/Administrator/Documents/RDDetRender-promo-1080p60.mp4"
BASE="-hide_banner -loglevel error -y"
BG="color=c=0x0B0D12:s=1920x1080:d=%s:r=60"

# ---------------------------------------------------------------- soundtrack (57 s, from the footage)
"$FF" $BASE -ss 45 -t 66 -i "$A" -vn \
  -af "afade=t=in:st=0:d=1.5,afade=t=out:st=63.5:d=2.0,volume=0.85" \
  -c:a pcm_s16le song.wav

# ---------------------------------------------------------------- 1. title (6 s)
"$FF" $BASE -f lavfi -i "$(printf "$BG" 6)" -vf "\
drawbox=x=770:y=330:w=380:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='RD DetRender':fontcolor=0xF2F3F5:fontsize=120:x=(w-text_w)/2:y=368,\
drawtext=fontfile='$REG':text='给节奏医生的关卡录视频':fontcolor=0xE3E6EA:fontsize=52:x=(w-text_w)/2:y=544,\
drawtext=fontfile='$REG':text='不用录屏 · 也不会音画不同步':fontcolor=0x9AA3AF:fontsize=34:x=(w-text_w)/2:y=628,\
fade=t=in:st=0:d=0.7" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s1.mp4

# ---------------------------------------------------------------- 2. the problem, plain card (9 s)
"$FF" $BASE -f lavfi -i "$(printf "$BG" 9)" -vf "\
drawbox=x=220:y=300:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='为什么不用录屏':fontcolor=0xFFFFFF:fontsize=64:x=220:y=336,\
drawtext=fontfile='$REG':text='电脑一卡，帧就掉了，画面一顿一顿':fontcolor=0xC7CCD3:fontsize=38:x=220:y=500,\
drawtext=fontfile='$REG':text='声音越录越偏，最后和画面对不上拍':fontcolor=0xC7CCD3:fontsize=38:x=220:y=586,\
fade=t=in:st=0:d=0.5" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s2.mp4

# ---------------------------------------------------------------- 3. what it does (9 s)
"$FF" $BASE -ss 60 -t 9 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
drawbox=x=0:y=780:w=1920:h=300:color=0x0B0D12@0.80:t=fill,\
drawbox=x=96:y=852:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='它不是录屏':fontcolor=0xFFFFFF:fontsize=60:x=96:y=888,\
drawtext=fontfile='$REG':text='游戏一帧一帧停下来，拍好一张，再走下一帧':fontcolor=0xC7CCD3:fontsize=34:x=96:y=980" \
  -t 9 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s3.mp4

# ---------------------------------------------------------------- 4. the sound (9 s)
"$FF" $BASE -ss 69 -t 9 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
drawbox=x=0:y=780:w=1920:h=300:color=0x0B0D12@0.80:t=fill,\
drawbox=x=96:y=852:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='声音也不是录的':fontcolor=0xFFFFFF:fontsize=60:x=96:y=888,\
drawtext=fontfile='$REG':text='每个音效先记下时间，最后按帧拼回去':fontcolor=0xC7CCD3:fontsize=34:x=96:y=980" \
  -t 9 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s4.mp4

# ---------------------------------------------------------------- 5. what you get (9 s)
"$FF" $BASE -ss 103 -t 9 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
eq=brightness=-0.30:saturation=0.55,\
drawbox=x=0:y=0:w=1920:h=1080:color=0x0B0D12@0.55:t=fill,\
drawbox=x=150:y=200:w=1060:h=520:color=0x0B0D12@0.90:t=fill,\
drawbox=x=222:y=270:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='你会得到什么':fontcolor=0xFFFFFF:fontsize=52:x=222:y=302,\
drawbox=x=224:y=418:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='一个 MP4，双击就能播':fontcolor=0xE3E6EA:fontsize=36:x=264:y=402,\
drawbox=x=224:y=502:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='30 到 240 帧每秒，自己选':fontcolor=0xE3E6EA:fontsize=36:x=264:y=486,\
drawbox=x=224:y=586:w=10:h=10:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$REG':text='声音和画面，一拍不差':fontcolor=0xE3E6EA:fontsize=36:x=264:y=570" \
  -t 9 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s5.mp4

# ---------------------------------------------------------------- 6. limitation, plain card (9 s)
"$FF" $BASE -f lavfi -i "$(printf "$BG" 9)" -vf "\
drawtext=fontfile='$BOLD':text='先说清楚一件事':fontcolor=0xE23B3B:fontsize=30:x=220:y=238,\
drawbox=x=220:y=292:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='只支持只用一首歌的关卡':fontcolor=0xFFFFFF:fontsize=62:x=220:y=322,\
drawtext=fontfile='$REG':text='一张谱面只放一次「播放音乐」':fontcolor=0xC7CCD3:fontsize=38:x=220:y=470,\
drawtext=fontfile='$REG':text='放了第二首的话，视频里也只会响第一首':fontcolor=0xC7CCD3:fontsize=38:x=220:y=556" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s6.mp4

# ---------------------------------------------------------------- 7. how to use (9 s)
"$FF" $BASE -ss 130 -t 9 -i "$A" -vf "\
scale=1920:1080:force_original_aspect_ratio=increase,crop=1920:1080,fps=60,\
eq=brightness=-0.34:saturation=0.45,\
drawbox=x=0:y=0:w=1920:h=1080:color=0x0B0D12@0.58:t=fill,\
drawbox=x=150:y=200:w=1060:h=500:color=0x0B0D12@0.90:t=fill,\
drawbox=x=222:y=266:w=64:h=4:color=0xE23B3B@1:t=fill,\
drawtext=fontfile='$BOLD':text='三步出片':fontcolor=0xFFFFFF:fontsize=52:x=222:y=298,\
drawtext=fontfile='$BOLD':text='1':fontcolor=0xE23B3B:fontsize=34:x=224:y=404,\
drawtext=fontfile='$REG':text='打开关卡编辑器，载入关卡':fontcolor=0xE3E6EA:fontsize=34:x=270:y=398,\
drawtext=fontfile='$BOLD':text='2':fontcolor=0xE23B3B:fontsize=34:x=224:y=482,\
drawtext=fontfile='$REG':text='左上角菜单选 Deterministic Render':fontcolor=0xE3E6EA:fontsize=34:x=270:y=476,\
drawtext=fontfile='$BOLD':text='3':fontcolor=0xE23B3B:fontsize=34:x=224:y=560,\
drawtext=fontfile='$REG':text='选好帧率，点 Start':fontcolor=0xE3E6EA:fontsize=34:x=270:y=554" \
  -t 9 -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s7.mp4

# ---------------------------------------------------------------- 8. install (6 s)
"$FF" $BASE -f lavfi -i "$(printf "$BG" 6)" -vf "\
drawtext=fontfile='$REG':text='安装':fontcolor=0x5C6470:fontsize=26:x=(w-text_w)/2:y=300,\
drawtext=fontfile='$MONO':textfile='cmd.txt':fontcolor=0xE3E6EA:fontsize=28:x=(w-text_w)/2:y=362,\
drawtext=fontfile='$REG':text='github.com/cyf112233/RDDetRender':fontcolor=0x9AA3AF:fontsize=30:x=(w-text_w)/2:y=452,\
drawtext=fontfile='$REG':text='Windows 一键安装，不用再装别的 mod':fontcolor=0x4E5661:fontsize=26:x=(w-text_w)/2:y=560,\
fade=t=out:st=5.3:d=0.7" \
  -c:v libx264 -preset medium -crf 20 -pix_fmt yuv420p -r 60 -an s8.mp4

# ---------------------------------------------------------------- concat + mux
printf "file 's1.mp4'\nfile 's2.mp4'\nfile 's3.mp4'\nfile 's4.mp4'\nfile 's5.mp4'\nfile 's6.mp4'\nfile 's7.mp4'\nfile 's8.mp4'\n" > list.txt
"$FF" $BASE -f concat -safe 0 -i list.txt -i song.wav \
  -map 0:v -map 1:a -c:v copy -c:a aac -b:a 192k -shortest -movflags +faststart "$OUT"

"$FF" $BASE -ss 2.0 -i "$OUT" -frames:v 1 poster.jpg

ls -l "$OUT" poster.jpg | awk '{print $5, $9}'
