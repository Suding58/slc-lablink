# แผนที่ซอร์ส SLC LabLink

เปิด [Classroom.slnx](../Classroom.slnx) ใน Visual Studio เพื่อดูแอป Windows, บริการ, โค้ดร่วม, ตัวติดตั้ง และโปรเจกต์ทดสอบตามกลุ่ม เว็บไซต์มีคำสั่ง build ของตัวเองใน `site/`

## หาโค้ดตามงาน

| งาน | โฟลเดอร์ |
| --- | --- |
| แถบเมนูและหน้าต่างหลักของผู้ดูแล | [src/Teacher/Shell](../src/Teacher/Shell) |
| ภาพสด ขยายจอ แชร์จอ และเสียง | [src/Teacher/Live](../src/Teacher/Live) · [src/Client/Media](../src/Client/Media) |
| กฎเว็บและแอป คำสั่งเครื่อง และรายการเปิดด่วน | [src/Teacher/Management](../src/Teacher/Management) · [src/Server/Management](../src/Server/Management) · [src/Student/DeviceControls](../src/Student/DeviceControls) |
| ค้นหาห้อง จับคู่เครื่อง ชื่อเครื่อง และแผนผัง | [src/Teacher/Rooms](../src/Teacher/Rooms) · [src/Client/Networking](../src/Client/Networking) · [src/Server/Enrollment](../src/Server/Enrollment) · [src/Server/Room](../src/Server/Room) |
| แชทและข้อความขึ้นหน้าจอ | [src/Teacher/Messaging](../src/Teacher/Messaging) · [src/Student/Notices](../src/Student/Notices) · [src/Server/Room](../src/Server/Room) |
| ประวัติและคิวส่งกิจกรรมจากเครื่องผู้ใช้ | [src/Teacher/History](../src/Teacher/History) · [src/Student/Activity](../src/Student/Activity) · [src/Server/Activity](../src/Server/Activity) |
| บัญชีผู้ดูแลและแหล่งทะเบียน | [src/Teacher/Settings](../src/Teacher/Settings) · [src/Server/Directory](../src/Server/Directory) |
| หน้าเข้าใช้งาน หน้ารอจับคู่ และโปรแกรมประจำเครื่องผู้ใช้ | [src/Student/Interface](../src/Student/Interface) · [src/Student/Agent](../src/Student/Agent) |
| โครงสร้างข้อความ API ที่ใช้ร่วมกัน | [src/Client/Contracts](../src/Client/Contracts) |
| ธีม ฟอนต์ และไอคอน Windows | [src/Desktop/Theme](../src/Desktop/Theme) · [src/Branding](../src/Branding) |
| ตัวติดตั้ง อัปเดต LAN และกลไกบีบอัดแพ็กเกจ | [src/UnifiedSetup/Wizard](../src/UnifiedSetup/Wizard) · [src/UnifiedSetup/Installation](../src/UnifiedSetup/Installation) · [src/UnifiedSetup/Packaging](../src/UnifiedSetup/Packaging) · [scripts](../scripts) |
| บริการเฝ้าโปรแกรมผู้ใช้และ Firewall | [src/StudentGuard](../src/StudentGuard) · [src/WebFirewall](../src/WebFirewall) |
| เว็บแนะนำ คู่มือ และหน้าดาวน์โหลด | [site](../site) |

## จุดเริ่มต้นของแต่ละส่วน

- แอปผู้ดูแลเริ่มที่ [Teacher/Program.cs](../src/Teacher/Program.cs) และเปิดเซิร์ฟเวอร์ในเครื่องผ่าน [Teacher/Hosting](../src/Teacher/Hosting)
- เซิร์ฟเวอร์ลงทะเบียน HTTP และ SignalR ใน [Server/Program.cs](../src/Server/Program.cs) และให้บริการตัวแสดงภาพจาก [Server/wwwroot](../src/Server/wwwroot)
- แอปผู้ใช้เริ่มที่ [Student/Program.cs](../src/Student/Program.cs) จากนั้นเลือกหน้ารอจับคู่หรือหน้าลงชื่อเข้าใช้ตามโปรไฟล์เครื่อง
- ตัวติดตั้งเริ่มที่ [UnifiedSetup/Program.cs](../src/UnifiedSetup/Program.cs) ภายใน solution มี [StudentSetup](../src/StudentSetup) สำหรับสคริปต์และโปรไฟล์เครื่องแบบเดิม

## Build และทดสอบ

```powershell
dotnet build Classroom.slnx -c Release
dotnet run --project tests/OutboxSmoke -c Release
dotnet run --project tests/StudentDirectorySmoke -c Release
```

ดูคำสั่งแพ็ก EXE และทดสอบ LAN ใน [README](../README.md) ดูการรันเว็บในเครื่องและการเผยแพร่ใน [คู่มือ GitHub และ Vercel](PUBLISHING.md) ผล build และข้อมูลทดสอบอยู่ในโฟลเดอร์ที่กำหนดไว้ใน [ไฟล์ตั้งค่า Git](../.gitignore)
