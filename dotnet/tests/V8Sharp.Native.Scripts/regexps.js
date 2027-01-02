const out=[]; const p=x=>out.push(JSON.stringify(x));
const subjects=['abcabc','aXbXc\nfoo bar\n','ünïcödé ÀÉ 12-34','','aaa','💩a💩b','foo.bar(1, "x\\"y")','  lead','ABCabc','a'.repeat(50),'x=1;y=22;z=333'];
const res=[/b/g,/a|b/y,/(a)(b)?(c)/g,/^.*$/gm,/\w+/g,/[^\x00-\x7f]+/g,/(?:)/g,/(?:)/gu,/./gu,/\s*(\w+)\s*=\s*(\d+)/g,/(.)\1/,/(.)\1/gi,/(?<=a)b/g,/(?<!a)b/g,/a{2,3}?/g,/"(?:[^"\\]|\\.)*"/g,/^(a+)+$/,/[a-c]/gi,/\bfoo\b/,/(?<n>\d+)-(?<m>\d+)/,/a*?$/g,/$/g,/[\u{1F4A9}]/gu,/\d+(?=;)/g,/é|À/gi];
for (let r=0;r<6;r++) for (const re of res) for (const s of subjects) { const line=[]; re.lastIndex=0; let m; line.push((m=re.exec(s))&&[m.index,...m],re.lastIndex); re.lastIndex=0; line.push(s.match(re),s.search(re)); re.lastIndex=0; line.push(s.replace(re,(...a)=>'<'+a.slice(0,-1).join('|')+'>'),s.replace(re,'[$&$1]'),s.split(re)); if(re.global) line.push([...s.matchAll(re)].map(m=>m.index)); p(line); }
let t=''; for (let i=0;i<60000;i++) t+='ab'; p(/(?:a|b)*c/.exec(t.slice(0,400))===null); p(/^(?:(a)|(b))*$/.exec(t).length); p((t+'c').replace(/(a)(b)/g,'$2$1').length);
let h=0; for(const c of out.join('\n')) h=(h*31+c.codePointAt(0))|0; console.log(out.length,h); 
