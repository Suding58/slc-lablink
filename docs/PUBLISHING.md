# เผยแพร่ SLC LabLink บน GitHub และ Vercel

ชุดนี้แบ่งเป็นโปรแกรม Windows และเว็บไซต์คู่มือแบบสแตติก เว็บไซต์ build จาก `site/` ด้วย Vite และ Tailwind CSS ส่วนเซิร์ฟเวอร์ของ SLC LabLink และข้อมูลในห้องทำงานบนเครื่องผู้ดูแล

## ก่อนนำซอร์สขึ้น GitHub

1. เตรียมซอร์สในเครื่องหรือใน repository แบบ Private ระหว่างตรวจไฟล์ แล้วเผยแพร่ใน repository แบบ Public ที่ [Suding58/slc-lablink](https://github.com/Suding58/slc-lablink)
2. เพิ่มซอร์ส โค้ดทดสอบ เอกสาร และภาพตัวอย่างใน `site/` ตรวจไฟล์ที่จะส่งด้วย `git status --short` และ `git diff --cached --stat`
3. แยกตัวติดตั้ง EXE, FFmpeg, MediaMTX, ข้อมูลห้อง, รายงานทดสอบ, รหัสกู้คืน, ไฟล์ตั้งค่าเครื่องและใบรับรองออกจาก source commit กฎสำหรับไฟล์เหล่านี้อยู่ใน `.gitignore`
4. เก็บ URL และ API Key ของโรงเรียนไว้ในเครื่องผู้ดูแลหรือที่จัดเก็บขององค์กร ตั้งค่าผ่านเมนู **แหล่งข้อมูลนักเรียน** หรือกำหนด `STUDENT_LOOKUP_API_URL` และ `STUDENT_LOOKUP_API_KEY` ในสภาพแวดล้อมของเซิร์ฟเวอร์หรือไฟล์ที่กำหนดใน `studentLookupEnvironmentFile` สำหรับการตั้งค่าผ่านสภาพแวดล้อม ให้ตรวจว่ากำหนดทั้งสองค่าเมื่ออัปเกรดจากรุ่นเดิม
5. รวม [สัญญาอนุญาตแบบ source-available](../LICENSE) ของโครงการและ [เครดิตส่วนประกอบภายนอก](THIRD_PARTY_NOTICES.md) ในซอร์ส ตรวจข้อกำหนดของ FFmpeg, MediaMTX และไลบรารีที่ใช้ก่อนแจกแพ็กเกจภายนอก รวมถึงลายเซ็น Authenticode ของไฟล์ติดตั้งตามนโยบายขององค์กร
6. สร้าง GitHub Release แท็ก `v1.0.0` แล้วแนบ EXE เป็นไฟล์ของ Release

[การเลือกสัญญาอนุญาตบน GitHub](https://docs.github.com/en/repositories/managing-your-repositorys-settings-and-features/customizing-your-repository/licensing-a-repository) · [วิธีเผยแพร่ GitHub Release](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

## ตั้งค่า Vercel

1. นำเข้า repository จาก GitHub ใน Vercel โดยให้ Vercel GitHub App เข้าถึงเฉพาะ repository ที่ต้องใช้
2. ตั้ง **Root Directory** เป็น `site` แล้วใช้ `site/vercel.json` เพื่อติดตั้งด้วย `npm ci` และ build เว็บไซต์ลง `dist`
3. ตรวจหน้าแรก `/` และคู่มือ `/guide/` รวมถึงลิงก์หัวข้อ เช่น `/guide/#pairing` ใน Preview Deployment
4. เมื่อพร้อม กำหนดสิทธิ์เข้าถึงเว็บไซต์ใน Vercel ตามกลุ่มผู้อ่าน สิทธิ์ของ repository และการเข้าถึงเว็บกำหนดแยกกัน

[เอกสาร Vercel สำหรับ GitHub](https://vercel.com/docs/git/vercel-for-github) · [เอกสารการตั้งค่าโปรเจกต์ Vercel](https://vercel.com/docs/project-configuration)

เว็บไซต์ใช้ลิงก์ GitHub ของโครงการจาก `site/index.html` โดยอัตโนมัติ หากต้องการชี้ไปยัง repository หรือไฟล์ Release อื่น ให้กำหนดตัวแปรด้านล่างใน Vercel แล้ว deploy ใหม่

| ตัวแปร | ค่าที่ใช้ |
| --- | --- |
| `VITE_GITHUB_REPOSITORY` | URL ของ repository โครงการบน GitHub |
| `VITE_GITHUB_RELEASE_URL` | URL ดาวน์โหลด EXE จาก GitHub Releases ของ repository เดียวกัน เว้นได้เพื่อเปิดหน้ารวม Releases |

## ตรวจหน้าเว็บในเครื่อง

จากราก repo ใช้ Node.js รุ่น 20.19 ขึ้นไปในสาย 20 หรือ 22.12 ขึ้นไป

```powershell
Set-Location site
npm ci
npm run dev
```

เปิด [หน้าแนะนำ](http://127.0.0.1:5173/) และ [คู่มือ](http://127.0.0.1:5173/guide/) ภาพในคู่มือสร้างจาก UI ของโปรแกรมจริงที่ใช้เครื่องและข้อมูลทดสอบ ใช้ `npm run build` เพื่อตรวจไฟล์สำหรับ Vercel

หากต้องการทดลองดาวน์โหลดผ่านเว็บในเครื่อง ให้ใส่ไฟล์ `SLC LabLink Setup 1.0.0.exe` ที่ `site/.local-downloads/` จากนั้นเปิด `/#download` ไฟล์นี้ใช้กับ dev server ในเครื่องและอยู่นอกผลลัพธ์ build
