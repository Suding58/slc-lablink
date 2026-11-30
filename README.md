<p align="center">
  <img src="src/Branding/SLC-LabLink-Title.png" alt="ไอคอน SLC LabLink" width="80">
</p>
<h1 align="center">SLC LabLink</h1>
<p align="center"><strong>ระบบจัดการห้องคอมพิวเตอร์สำหรับ Windows ผ่าน LAN</strong></p>
<p align="center">v1.0.1 · Windows x64 · ตัวติดตั้งไฟล์เดียว · <a href="LICENSE">สัญญาอนุญาต</a></p>
<p align="center">
  <a href="#screenshots">ภาพหน้าจอ</a> ·
  <a href="#install">ติดตั้งและเริ่มใช้งาน</a> ·
  <a href="#development">Build จากซอร์ส</a> ·
  <a href="docs/SOURCE_STRUCTURE.md">แผนที่ซอร์ส</a>
</p>

SLC LabLink ช่วยให้ผู้ดูแลห้องคอมพิวเตอร์ดูหน้าจอ แชร์ภาพ และจัดการเครื่องผู้ใช้จากเครื่องเดียว แอปผู้ดูแลเปิดเซิร์ฟเวอร์ประจำห้องบนเครื่องผู้ดูแล ส่วนเครื่องผู้ใช้ค้นหาห้องผ่าน LAN แล้วส่งคำขอให้ผู้ดูแลอนุมัติ

<a id="screenshots"></a>

## ภาพจากโปรแกรม

<p align="center">
  <img src="site/public/assets/map.png" alt="แผนผังห้องที่แสดงเครื่องผู้ดูแล เครื่องผู้ใช้ ทางเดิน และสถานะของแต่ละโต๊ะ" width="900">
</p>

แผนผังห้องจากโปรแกรมจริงพร้อมข้อมูลทดสอบ ผู้ดูแลวางเครื่องตามตำแหน่งโต๊ะและเลือกเครื่องเป็นกลุ่มตามแถวหรือคอลัมน์ได้

<details>
<summary>ดูตัวติดตั้งและหน้าลงชื่อเข้าใช้งาน</summary>

**ตัวติดตั้ง** เลือกบทบาทของเครื่องก่อนตั้งค่าห้อง

![ตัวติดตั้ง SLC LabLink หน้าเลือกบทบาทผู้ดูแลหรือผู้ใช้](site/public/assets/setup.png)

**หน้าลงชื่อเข้าใช้** ผู้ใช้กรอกเลขประจำตัวก่อนเริ่มใช้งาน

![หน้าลงชื่อเข้าใช้ด้วยเลขประจำตัวบนเครื่องผู้ใช้](site/public/assets/student.png)

</details>

## ฟีเจอร์หลัก

| ส่วน | ทำอะไรได้ |
| --- | --- |
| ภาพสดและแชร์จอ | เปิดหรือปิดภาพย่อ ขยายจอ ดูหรือควบคุมเครื่อง และส่งสด ค้างภาพ หรือหยุดแชร์ตามเครื่องที่เลือก |
| จัดการเครื่อง | ล็อกหน้าจอ เมาส์ หรือคีย์บอร์ด ตั้งกฎเว็บและแอป จัดการเสียง ส่งไฟล์ เปิดงาน และสั่งปิดหรือรีสตาร์ตด้วยเวลานับถอยหลัง |
| เครื่องมือห้อง | จัดแผนผังตามโต๊ะจริง ตั้งตำแหน่งผู้ดูแล กำหนดทางเดิน เลือกเครื่องเป็นกลุ่ม และรับไฟล์กลับ |
| ข้อความ | แชทรายเครื่อง รับคำขอความช่วยเหลือ ส่งประกาศขึ้นจอ และตรวจผลรับทราบข้อความเร่งด่วน |
| ประวัติและทะเบียน | ดูเวลาเข้า–ออกและการใช้งานแอป ใช้ API ผ่าน HTTPS หรือนำเข้าทะเบียนจาก CSV, JSON หรือ SQLite |
| บำรุงรักษา | ดูเวอร์ชันและสั่งอัปเดตเครื่องผู้ใช้ผ่าน LAN ซ่อมแซมการติดตั้ง และเปิด Log |

<a id="install"></a>

## ติดตั้งและเริ่มใช้งาน

ใช้ **Windows x64**, **Microsoft Edge WebView2 Runtime** และเครือข่าย LAN ที่เครื่องในห้องติดต่อกันได้ ตัวติดตั้งรวมส่วนประกอบของโปรแกรมไว้ใน EXE เดียว

1. ดาวน์โหลด `SLC-LabLink-Setup-1.0.1.exe` จาก [GitHub Release v1.0.1](https://github.com/Suding58/slc-lablink/releases/tag/v1.0.1) หรือสร้างไฟล์ตามขั้นตอน [Build จากซอร์ส](#development)
2. ที่เครื่องหลัก เลือก **ผู้ดูแล** ตั้งชื่อห้องและบัญชีผู้ดูแล จากนั้นเปิดโปรแกรม
3. ที่เครื่องอื่น เลือก **ผู้ใช้** แล้วกรอกชื่อห้องเดียวกัน โปรแกรมจะค้นหาห้องผ่าน LAN
4. ผู้ดูแลตรวจชื่อเครื่องและกดอนุมัติ ผู้ใช้จึงลงชื่อด้วยเลขประจำตัวหรือใช้สิทธิ์เข้าห้องตามที่ผู้ดูแลกำหนด

เครื่องผู้ใช้ติดตั้งรอได้แม้เครื่องผู้ดูแลยังปิดอยู่ เมื่อพบห้องแล้วจึงส่งคำขอจับคู่ หากใช้ API ทะเบียนภายนอก ให้กำหนด URL แบบ HTTPS และ API Key ในเมนู **แหล่งข้อมูลนักเรียน** บนเครื่องผู้ดูแล ผู้ดูแลยังเลือกนำเข้าทะเบียนจากไฟล์ได้

เครื่องผู้ใช้ v1.0.0 อัปเดตผ่าน LAN ได้จาก **ตัวติดตั้ง → อัปเดตโปรแกรม → ผู้ใช้** เมื่อเครื่องผู้ดูแลเผยแพร่ v1.0.1 แล้ว สำหรับเครื่องผู้ใช้ v1.0.1 ขึ้นไป ผู้ดูแลเลือกเครื่องและสั่งอัปเดตได้จาก **จัดการเครื่อง → เครื่องและเสียง**

### เปิดคู่มือภาษาไทยในเครื่อง

คู่มือเว็บมีวิธีติดตั้ง จับคู่ ใช้ฟีเจอร์ และแก้ปัญหา พร้อมภาพประกอบและช่องค้นหา รันคำสั่งจากรากโปรเจกต์ในหน้าต่าง PowerShell

```powershell
Set-Location site
npm ci
npm run dev
```

จากนั้นเปิด [คู่มือบนเครื่องนี้](http://127.0.0.1:5173/guide/) หรือดู [วิธีเผยแพร่เว็บไซต์บน Vercel](docs/PUBLISHING.md)

## โครงสร้างโปรเจกต์

| ส่วน | ซอร์ส |
| --- | --- |
| แอป Windows ผู้ดูแลและผู้ใช้ | [src/Teacher](src/Teacher) · [src/Student](src/Student) |
| เซิร์ฟเวอร์และบริการ Windows | [src/Server](src/Server) · [src/StudentGuard](src/StudentGuard) · [src/WebFirewall](src/WebFirewall) |
| โค้ดร่วม ธีม และทรัพยากร | [src/Client](src/Client) · [src/Desktop](src/Desktop) · [src/Branding](src/Branding) |
| ตัวติดตั้งและเครื่องมือ build | [src/UnifiedSetup](src/UnifiedSetup) · [scripts](scripts) |
| เว็บไซต์และชุดทดสอบ | [site](site) · [tests](tests) |

แอป Windows ใช้ **Avalonia** เซิร์ฟเวอร์ใช้ **ASP.NET Core**, **SignalR** และ **SQLite** คำสั่งและข้อมูลส่งผ่าน HTTPS ส่วนภาพใช้ WebRTC ร่วมกับ **FFmpeg** และ **MediaMTX** เว็บคู่มือใช้ **Vite** และ **Tailwind CSS** เปิด [Classroom.slnx](Classroom.slnx) ใน Visual Studio หรือดู [แผนที่ซอร์สตามฟีเจอร์](docs/SOURCE_STRUCTURE.md)

<a id="development"></a>

## Build จากซอร์ส

ใช้ **Windows x64** และ **.NET 10 SDK** เปิด PowerShell ที่รากโปรเจกต์

```powershell
dotnet build Classroom.slnx -c Release
.\scripts\Get-Dependencies.ps1
.\scripts\Build-UnifiedSetup.ps1 -Staging .\artifacts\stage -Output .\artifacts\installer -Dependencies .\vendor
```

ไฟล์ที่ได้อยู่ที่ `artifacts/installer/SLC LabLink Setup.exe` ตัวติดตั้งเก็บส่วนของโปรแกรมที่ซ้ำกันเพียงครั้งเดียวเพื่อลดขนาดไฟล์ ตั้งรุ่นที่แสดงและเลขจัดลำดับอัปเดต LAN ใน [src/Directory.Build.props](src/Directory.Build.props)

### ตรวจผลหลัง build

- ใช้ `--verify-bundle <report-path>` กับ EXE ตัวติดตั้งเพื่อตรวจไฟล์ภายในและค่า SHA-256
- รัน `dotnet run --project tests/OutboxSmoke -c Release` และ `dotnet run --project tests/StudentDirectorySmoke -c Release` เพื่อตรวจคิวในเครื่องและแหล่งทะเบียน
- รัน `node tests/management-smoke.mjs <server.exe>` และ `node tests/room-workflow-smoke.mjs <server.exe>` ทีละชุด เพราะใช้พอร์ตทดสอบร่วมกัน
- รัน `node tests/smoke.mjs <server.exe> <mediamtx.exe> <ffmpeg.exe> <playwright-core-directory>` สำหรับทดสอบแอปฝั่งเซิร์ฟเวอร์และภาพ WebRTC บน Windows

## ผู้พัฒนา

**SAMSUDIN MAMA** · [GitHub · Suding58](https://github.com/Suding58)

## สัญญาอนุญาต

SLC LabLink เปิดซอร์สให้ดูและนำไปใช้ตามสัญญาอนุญาตแบบ **source-available** โรงเรียนและบริษัทใช้ภายในได้ทุกประเภทการใช้งาน ผู้ใช้แก้ไขและแจกสำเนาฟรีได้โดยแนบประกาศลิขสิทธิ์และสัญญาอนุญาต การขายตัวโปรแกรมหรือเก็บเงินเพื่อให้ได้สำเนาต้องได้รับอนุญาตเป็นลายลักษณ์อักษรจากผู้ถือลิขสิทธิ์ ค่าบริการเสริม เช่น ติดตั้ง อบรม หรือสนับสนุน เก็บได้เมื่อผู้รับยังรับสำเนาโปรแกรมฟรีได้โดยไม่ต้องซื้อบริการนั้น [ข้อกำหนดฉบับเต็ม](LICENSE) · [เครดิตและสัญญาอนุญาตของส่วนประกอบภายนอก](docs/THIRD_PARTY_NOTICES.md)
