## 2026.12.30.0955

### Eklendi
- Simülasyon, hedefte yer yetmediğinde silinecek her eski yedeği "Yer aç" adıyla ayrı bir işlem olarak gösterir: hangi yedek, ne kadar yer açılır, sonra ne kadar boş kalır. Saklama kuralı gereği yedekten sonra silinenler de ayrı satırdadır
- Yer yetmiyor ve "Hedef diskte yer kalmazsa en eski yedekleri sırayla sil" seçeneği kapalıysa simülasyon, seçenek açılırsa yedeğin sığıp sığmayacağını ve kaç eski yedeğin silineceğini yazar
- İş ayrıntısındaki "Adım adım" listesinde her öğenin yanında o çalışmadaki yedeğinin boyutu, hedefteki bütün yedeklerinin kapladığı yer ve günlük büyümesi yazar; "İş" satırı işin tamamını gösterir. Simülasyon da işin yedeklerinin şimdi ve bitince kaplayacağı yeri gösterir
- Günlük büyüme, hedefte duran en eski ve en yeni tam yedeğin farkından hesaplanır; tek yedeği olan öğelerde, log ve fark yedeklerinde yazılmaz

## 2026.12.30.0922

### Eklendi
- Simülasyon: iş ayrıntısındaki "Simülasyon" düğmesi, sıradaki çalışmayı yedek almadan ve hiçbir yedeği silmeden işlem işlem hesaplar. Kontrolleri (Windows görevi, kaynaklar, SQL Server bağlantısı ve yetkileri, hedefe yazma), silinecek eski yedekleri, yazılacak dosyaları ve her öğeden sonra diskte kalan yeri gösterir; yedek sığmıyorsa hangi öğede ne kadar yer eksik kalacağını yazar
- Simülasyonun silme kararları gerçek yedeğin kullandığı kurallardan, boyutları öğelerin son yedeklerinden alınır; hiç yedeği olmayan öğenin boyutu tahmindir ve ~ ile gösterilir. Bulut hedeflerinde boş alan hesaplanmaz; eşitleme ve birebir gönderim işlerinde yalnızca kontroller yapılır

## 2026.12.30.0854

### Eklendi
- Always On dinleyicisine bağlanan SQL Server işi gruptaki bütün sunucuları tanır ve her veritabanını bulunduğu sunucudan alır. Yük devrinden sonra gruba girmeyen veritabanları yedeksiz kalmaz; SQL Server'ın o an hangi sunucuda çalıştığı sonucu değiştirmez. Mevcut işlerde de kendiliğinden açıktır; Veritabanı sekmesindeki "Bütün Always On sunucularından al" kutusundan kapatılabilir. Doğrudan bir sunucuya bağlanan iş, önceki gibi yalnızca o sunucuyu yedekler
- Sistem veritabanları (master, model, msdb) gruptaki her sunucudan alınır; ana sunucu dışındakiler sunucu adını da taşır (master_SUNUCU2)
- Bağlanılan sunucunun diski okunamıyorsa Always On veritabanları, diski okunabilen öteki sunucudaki eşitlenen kopyadan alınır. Eşitlenmeyen kopya kullanılmaz
- Dinleyici yanıt vermezse iş, önceki çalışmadan bilinen sunuculara doğrudan bağlanır

### Değişti
- Sunuculardan birine ulaşılamazsa alınamayan veritabanları adlarıyla uyarı olarak yazılır, kalanlar yedeklenir

## 2026.12.30.0821

### Eklendi
- SQL Server başka bir sunucuya geçince (Always On yük devri) bu, geçişten sonraki ilk yedekte bir kez uyarı olarak bildirilir: önceki ve şimdiki sunucu, Windows küme olaylarından okunan neden ve saatleriyle. Geri dönüş de bildirilir. Önceden geçiş fark edilmeden günlerce sürebiliyordu
- Akşam ön kontrolü de sunucu değişikliğini haber verir

## 2026.12.30.0810

### Eklendi
- Always On yük devrinden sonra bağlanılan sunucuda bulunmayan veritabanları (gruba girmeyenler) adlarıyla uyarı olarak bildirilir; önceden sessizce atlanıyordu. Akşam ön kontrolü de bunu önceden haber verir

### Düzeltildi
- SQL Server, Backup360'ın çalıştığı bilgisayardan başka bir sunucuya geçince (Always On yük devri) yedekler alınıp gönderilemiyordu: dosya öteki sunucunun diskine yazılıyor, Backup360 onu kendi diskinde arıyordu. Artık öteki sunucunun yönetim paylaşımından (\\SUNUCU\Y$\...) okunup gönderilir
- Öteki sunucunun diski okunamıyorsa iş, bütün veritabanlarını boşuna yedeklemeden başta durur ve ne yapılacağını yazar; log yedeği de alınmadığı için zincir bölünmez
- Öteki sunucuda kalmış log yedekleri sonraki çalışmada gönderilir; kalmış tam yedekler ancak yenileri gönderilince silinir
- Yeni adla geri yükleme, SQL Server başka bir sunucudayken de çalışır

## 2026.12.29.0847

### Eklendi
- SQL Server tam yedeği sistem veritabanlarını (master, model, msdb) da alır: oturumlar, sunucu ayarları ve SQL Agent işleri bunlardadır. Mevcut işlerde de kendiliğinden açıktır; işin Veritabanı sekmesinden kapatılabilir. Fark ve log işleri değişmez
- Çalışma günlüğü, sistem veritabanlarının hangi sunucudan alındığını yazar. Always On bu veritabanlarını eşitlemez; her sunucu için ayrı iş gerekir

### Düzeltildi
- Geri yükleme sınavı ve yeni adla geri yükleme, sağlam master yedeğini "bozuk" saymaz: master kopyasında her zaman hata veren DBCC CHECKDB orada çalıştırılmaz, yedek geri yüklenerek sınanır

## 2026.12.29.0831

### Değişti
- Disk dolmak üzere uyarısı, yedek hedefi olan diskte sıradaki yedeğin sığdığını ve diski neyin doldurduğunu da yazar: bu işin yedekleri, diğer işlerin yedekleri, başka dosyalar ve günde yazılan miktar
- Açık disk uyarısındaki rakamlar her denetimde güncellenir; önceden uyarının ilk açıldığı andaki rakamlar kalıyordu

### Düzeltildi
- Disk uyarısındaki boş alan yüzdesi yukarı yuvarlanmaz: %9,8 artık "%10" görünmez

## 2026.12.28.1354

### Düzeltildi
- Eski yedek, ancak yenisi hedeften geri okunup karşılaştırıldıktan sonra silinir; önceden aynı anda biten başka bir dosya, karşılaştırma sürerken eskisini silebiliyordu
- Karşılaştırmada bozuk çıkan kopya hedefte kalmaz; önceden en yeni yedek sayılıp sağlam eskisinin silinmesine yol açabilirdi
- Klasör eşitleme, bir yedek işinin o an yazdığı yarım kopyayı göndermez

## 2026.12.25.1432

### Düzeltildi
- Görev planının çalıştırdığı "Elle" iş mesai saatinde ertelenince mesai bitiminde başlar; önceden hiç başlamıyordu
- Mesaiye denk gelen günlük ya da haftalık plan bütün olarak bekler ve mesai bitince bütün adımlarıyla çalışır; önceden ertelenen işin ardındaki adımlar o gün çalışmıyordu
- Zamanlaması plana taşınan iş gece öncesi ön kontrolde ve disk doluluk tahmininde kalır
- Bir adımın zaman aşımına uğraması planı "Kullanıcı iptal etti" diye bitirmez; adım hatalı sayılır ve "hata olursa" oku çalışır
- Panodaki aktarılan veri, plan ile işini iki kez saymaz
- Başka oturumda çalışan zamanlanmış yedek denetimi durdurulabilir

## 2026.12.24.1044

### Eklendi
- İş ayrıntısı penceresinden işlem yapılabilir: Şimdi çalıştır (iş sürerken Durdur), Düzenle ve Başka işe bağla
- Başka işe bağla, görev planı ekranını bu iş ilk kutu olarak açar; soldan tıklanan ikinci iş kendiliğinden bağlanır. İşin planı varsa o plan açılır

## 2026.12.24.0915

### Eklendi
- Görev Planları sayfası: işler görsel olarak kutular halinde dizilir ve oklarla birbirine bağlanır; biri bitince sıradaki kendiliğinden başlar
- Oklara koşul verilebilir: başarılıysa, hata olursa ya da her durumda. Plan çalışırken her kutu kendi durumunu canlı gösterir
- SQL Server bakım adımları: bütünlük denetimi (CHECKDB), dizinleri düzenleme, dizinleri yeniden oluşturma, istatistikleri güncelleme ve T-SQL komutu. Bağlantı bilgisi var olan SQL Server işinden alınır
- Hazır "SQL bakım planı": denetim, dizin bakımı ve istatistikler bağlı olarak gelir; tabloları kilitlemez
- Planların kendi zamanlaması vardır; saati kaçan plan bilgisayar açılınca çalıştırılır. Yarıda kalan plan kendiliğinden yinelenmez

### Değişti
- Bir görev planında kullanılan iş silinirken uyarı verilir

## 2026.12.23.1730

### Düzeltildi
- Zamanlama saatinde zaten sürmekte olan yedek (ör. az önce elle başlatılan) artık o saatin yedeği sayılır. Önceden saat kaçırılmış sanılıyor, iş bitince aynı yedek ikinci kez baştan alınıyordu. Süren çalışma hatayla biterse yedek yine yeniden denenir
- Bugünkü eski yedeklerin silinmesi istendiğinde hedefte silinecek yedek yoksa günlükte bu açıkça yazar

## 2026.12.23.1549

### Eklendi
- "Şimdi çalıştır" artık yalnızca değişenlerin mi yoksa her şeyin tam yedeğinin mi alınacağını sorar. Tam yedekte değişmeyen klasörler de atlanmaz; işin ayarı değişmez ve sonraki fark yedekleri bu yeni tam yedeğe dayanır
- Bugün zaten yedek almış iş elle yeniden başlatılırken, yeni yedek alınınca bugünkü eskilerin silinip silinmeyeceği sorulur. Önceki günlere, her öğenin en yeni yedeğine ve fark yedeğinin dayandığı tam yedeğe dokunulmaz; yeni yedek alınamazsa hiçbir şey silinmez

## 2026.12.22.1343

### Düzeltildi
- Silinen işin numarası yeni işe verilebiliyor, yeni iş eskisinin geçmişini ve bekleyen log yedeklerini devralabiliyordu. Numaralar artık yeniden kullanılmaz
- Yerel diske ya da ağ klasörüne yazılan yedek, diske işlenmeden bitmiş sayılıyordu; elektrik kesilirse son adıyla bozuk dosya kalabilirdi. Artık önce diske işlenir
- Gönderilemeyen log yedeği saklanırken yarım kalan kopya sonraki çalışmada gönderilebiliyordu
- Taşıma kuralı ile başlangıç listesi ayrı kaydediliyordu; arada kesilirse "yalnızca yeni dosyalar" kuralı eski dosyaları da taşıyabilirdi
- Aynı anda çalışan iki görev aynı sorunu iki kez kaydedip bildirebiliyordu; aynı anda denenen yanlış parolaların bazıları sayılmıyordu
- Silinen işin açık sorunları Sorunlar sayfasında kalıyordu
- Yeniden adlandırılan iş, Yedek Sağlığı ve Sorunlar sayfalarında eski adıyla görünüyordu

### Değişti
- Birden çok adımlı kayıtlar tek işlemde yazılır: ya hepsi yazılır ya hiçbiri
- Ayar veritabanı ilk açılışta yeni şemaya geçirilir, işe bağlı kayıtlar yabancı anahtarla korunur. Kayıtlar korunur; önceki sürüm de bu veritabanını açabilir

## 2026.12.22.1053

### Düzeltildi
- Always On: az kullanılan veritabanında, ölçüm anında yolda olan birkaç KB günlük yüzünden "replika 15 dakika geride" uyarısı çıkıyor ve yedek işi her gece uyarılı bitebiliyordu. Gecikme artık birkaç saniye arayla yeniden ölçülür, yalnızca her ölçümde sürüyorsa bildirilir. Veri akışı durmuş replika yine beklenmeden bildirilir
- Always On gecikme uyarısının metni, yedek başka replikadan alınmışken de yedeğin eski olduğunu düşündürüyordu; düzeltildi

## 2026.12.22.1041

### Eklendi
- SQL Server işlerine "SQL Server yedeğini 7z'ye koymadan gönder" seçeneği eklendi (Sıkıştırma sekmesi, kapalı gelir). SQL Server'ın zaten sıkıştırdığı yedek arşive konmadan .bak (log işinde .trn) olarak gider; arşivleme ve arşiv testi süresi ortadan kalkar. CHECKSUM, RESTORE VERIFYONLY ve hedefteki kopyanın karşılaştırılması sürer. Parolalı işte ve SQL Server'ın sıkıştıramadığı yedekte seçili biçim kullanılır
- Arşivlenmemiş .bak ve .trn yedekleri geri yüklenir, denetlenir ve saklama kuralına girer. Eski arşivlerle aynı zincirde kullanılabilirler

### Değişti
- Seçenek açıldığında ya da kapatıldığında eski türdeki yedekler de süreleri dolunca silinir; yerine yenisi gelmeyen öğenin son yedeği korunur
- Eşitlemede seçilen dosyalar ve sıra, SQL yedeğinin uzantısı değişince de geçerli kalır

## 2026.12.22.1028

### Eklendi
- İş penceresinin Günlük sekmesine ve Canlı Günlük sayfasına "Günlüğü kopyala" düğmesi eklendi. İş sürerken günlükte seçilen satırlar artık üç saniyede bir silinmiyor, Ctrl+C ile de alınabiliyor

### Değişti
- Yerel diske ve ağ klasörüne gönderilen büyük arşivin parmak izi kopyalanırken hesaplanır; önceden dosya bunun için bir kez daha baştan sona okunuyordu. Hedefteki kopya yine geri okunup karşılaştırılır
- Hızlı yedek denetimi, disk ve ağ klasörü hedeflerinde yalnızca her öğenin en yeni yedeğini (fark yedeğiyse dayandığı tam yedeği de) ve daha önce bozuk bulunanları baştan sona okur, eskilerin boyutuna bakar. Önceden her hafta bütün yedekler okunuyordu. Tam kontrol yine hepsini okur
- Pano sunucuyu daha az yorar: görev saatleri için 30 saniyede bir PowerShell başlatılmaz (en çok 5 dakikada bir), veritabanı raporu dakikada bir yerine 5 dakikada bir okunur, pencere küçültülmüşken hiçbir şey okunmaz. Always On durumu yine dakikada bir yenilenir
- tar.zst en yüksek seviyenin altında en çok 4 çekirdekle sıkıştırılır; aynı boyutta yaklaşık iki kat hızlıdır. Çekirdek sınırı ve düşük etki modu geçerlidir
- İşlerin yedek kayıtları için veritabanına dizin eklendi; çok yedeği olan kurulumlarda disk tahmini daha hızlı okunur

## 2026.12.22.1002

### Değişti
- Disk uyarısı, diski neyin doldurduğunu yazar: bu işin yedekleri, diğer işlerin yedekleri ve başka dosyalar kaç GB, günde ne kadar yazılıyor
- "Hedef diskte yer kalmazsa en eski yedekleri sırayla sil" açık olan işte saklama süresinin tamamı diske sığmıyorsa hata yerine uyarı verilir: yedek yine alınır, diske kaç günlük yedek sığdığı söylenir
- SFTP sunucusunun anahtarı ve FTPS sunucusunun kendinden imzalı sertifikası ilk bağlantıda kaydedilir; sonra farklı bir kimlik gelirse bağlanılmaz. Önceden her sunucu kabul ediliyordu. Sunucu gerçekten değiştiyse hedef aynı adla yeniden tanımlanır. Mevcut hedefler ilk bağlantıda kendiliğinden kaydedilir

### Düzeltildi
- Disk tahmini, yer yetmeyince süresi o gün dolan yedeğin önce silineceğini varsayıyordu; "yer kalmazsa sil" seçeneği kapalı olan iş bunu yapmıyordu ve yeni yedek sığmayabiliyordu. Artık yer yetmezse yalnızca süresi o gün dolan yedekler yenisinden önce silinir; süresi dolmamış yedeğe dokunulmaz
- Günde bir çalışan iş aynı gün elle yeniden çalıştırılınca gecelik miktar tahmini bir hafta boyunca fazla çıkıyor, gereksiz disk uyarısı doğuruyordu
- Yerel disk ve ağ klasörü hedefinin içindeki klasör bağlantıları (junction) izleniyordu; saklama kuralı hedefin dışındaki dosyaları silebiliyordu. Bağlantılar artık listelenmez, onlara yazılmaz ve silinmez
- Geri yüklemede indirilen dosya, hedefin bildirdiği parmak iziyle karşılaştırılıyordu; hedefte değiştirilmiş bir yedek fark edilmiyordu. Artık gönderilirken kaydedilen parmak izi esas alınır
- MySQL ve PostgreSQL yedeğinde "-" ile başlayan veritabanı adı araca seçenek olarak geçebiliyordu; artık açık bir hatayla reddedilir

## 2026.12.22.0914

### Düzeltildi
- SQL Server log yedeği alındıktan sonra iş durdurulursa, sunucu yeniden başlarsa, doğrulama, sıkıştırma ya da gönderim başarısız olursa veya çalışma yarım kalırsa log dosyası siliniyordu; SQL Server o parçayı bir daha vermediği için log zincirinde boşluk kalıyordu. Dosya artık bekletilir, işin sonraki çalışmasında kendi alındığı zamanla arşivlenir, doğrulanır ve gönderilir
- Tam yedek işi birkaç gün başarısız olunca log işinin saklama kuralı, elde kalan tam yedeğin loglarını da siliyordu; o tam yedekten ileri gidilemiyordu. Disk dolunca yer açma da bu logları silebiliyordu. Her veritabanının en yeni tam yedeğinden sonraki loglar artık silinmez; yeni tam yedek alındıkça eskileri silinir. İş penceresindeki saklama bilgisi de aynı kuralı gösterir
- Yerel diske ve ağ klasörüne 64 MB'tan küçük dosyalar doğrudan son adlarıyla yazılıyordu; kopya yarıda kalınca yarım dosya en yeni yedek gibi görünüyordu. Artık önce geçici adla yazılır, tamamlanınca adlandırılır
- İş başında eski yedekler silinirken ayar veritabanı o an meşgulse iş hiçbir şey yedeklemeden düşüyordu; artık not yazılır ve yedek alınır. 5 dakikalık saklama görevi de bu hatada durmaz
- Belirli bir log noktasına geri yüklerken seçilen log, kullanılan tam yedekten önceye düşüyorsa veritabanı seçilen zamana değil tam yedeğin anına dönüyor ve işlem başarılı görünüyordu; artık açık bir hatayla durur, yarım veritabanı bırakılmaz

## 2026.12.21.1002

### Düzeltildi
- Diskte süresi o gece dolacak yedek dururken "diskte yer yetersiz: eski yedekler silindikten sonra da bir sonraki yedeğe yer yok" hatası veriliyordu (ör. 81 GB boş, gecede 92 GB, 4 gün saklama). Yer yetmeyince iş yazarken en eski yedeği zaten siliyor; süresi o gün dolan yedek birkaç dakika erken gidiyor ve yeni yedek sığıyor. Tahmin artık bunu hesaba katıyor. Süresi dolmamış yedekler silinmeden yer açılamıyorsa yine uyarılır
- Aynı nedenle "x gün sonra dolar" uyarısı bir gün erken veriliyordu ve önerilen saklama süresi gereğinden kısaydı

## 2026.12.21.0932

### Eklendi
- İş düzenleme ekranında Kaynaklar sekmesine "Klasör içindekiler…" penceresi eklendi: klasör klasör yedeklemede alt klasörler işaretlenir, işaretsiz olan yedeklenmez; "En üste / Yukarı / Aşağı / En alta" ile sıralanır, üstteki önce sıkıştırılıp gönderilir. Kaynağa sonradan eklenen klasör yine yedeklenir ve sona gelir
- Aynı pencerede "Klasörün kendi dosyalarını tek tek yedekle" seçeneği: işaretlenirse kökteki her dosya ayrı yedek olur, seçilip sıralanabilir. İşaretlenmezse dosyalar eskisi gibi tek "_KokDosyalar" arşivinde toplanır
- Kaynak listesinde "Yukarı / Aşağı": kaynaklar listedeki sırayla yedeklenir
- Klasör eşitlemede "Dosya ekle" (farklı klasörlerden tek tek dosya), "Yukarı / Aşağı" ve "Klasör içindekiler…": klasördeki dosyalar işaretlenir ve sıralanır, işaretsiz dosya gönderilmez (hedefteki eski kopyası silinmez). Seçim ve sıra tarihsiz adla tutulur; ertesi günün "Satis_FULL_…" dosyası da aynı sırada gider
- Süresi geçen yedekler işin bir sonraki çalışmasını beklemeden 5 dakikada bir silinir (yeni "Backup360-Saklama" görevi; program bir kez açılınca kurulur). Kural iş çalışırken uygulananın aynısıdır: her öğenin en yeni yedeği ve fark yedeğinin dayandığı tam yedek korunur. Yalnızca bu bilgisayardan erişilen hedeflere uygulanır, çalışmakta olan işe dokunulmaz; işin kilidi alınmadığı için tam o anda başlayan yedek atlanmaz

### Değişti
- Bulut ya da sunucu hedefi olan işte aynı anda 4 dosya gönderiliyor; önceden 2 idi. Sırada bekleyen arşiv sayısı 3'ten 1'e indi, diskteki geçici dosya sayısı değişmedi. Yalnızca yerel/ağ hedefli işler eskisi gibi
- Google Drive'a dosyalar 16 MB yerine 64 MB'lık parçalarla gönderiliyor; her parçadan sonraki bekleme daha az zaman alıyor

### Düzeltildi
- Çalışma günlüğünde "Kaynak kullanımı" satırı "Özet" satırından sonra yazılıyordu; özet artık son satır

## 2026.12.21.0827

### Eklendi
- İş penceresinde, disk satırının altında yerel hedefte gerçekte ne durduğu yazıyor: bu işin kaç günlük yedeği olduğu (tarih aralığı, dosya sayısı, boyut), son çalışmada kaç eski yedeğin silindiği ve ne kadar yer açıldığı, saklama süresi geçtiği halde silinmemiş yedekler (kırmızı), iş klasöründe saklama kuralının dokunmadığı dosyalar ve aynı diskte başka işlerin ve dosyaların ne kadar yer kapladığı. Hiçbir şey silinmez; karar, silmeyi yapan kodla aynı kuraldan gelir
- Silinen her eski yedeğin boyutu çalışmanın günlüğüne yazılıyor

### Değişti
- Program açıkken yeniden başlatılırsa ikinci bir pencere açılmıyor, açık olan pencere öne geliyor. Önceden her başlatma yeni bir giriş penceresi açıyordu. Zamanlanmış yedekler ve sunucudaki başka kullanıcıların oturumları etkilenmiyor

### Düzeltildi
- Always On: replikaya gönderilmeyi ya da uygulanmayı bekleyen günlük yoksa eşitlenen replika geride sayılmıyor. Önceden yalnızca son işlem saatleri karşılaştırılıyordu; az kullanılan veritabanlarında replikada eksik veri yokken "Replika birincilin 15 dakika gerisinde" uyarısı çıkıyordu. Veri akışı durdurulmuş replikada gecikme eskisi gibi gösteriliyor
- Veritabanı işi uyarıyla bitince "Bazı dosyalar yedeklenemedi" yazmıyor; Always On uyarısında bunu söylüyor, gönderim sırasında doğan uyarı (ör. eski yedekler silinemedi) önce gösteriliyor

## 2026.12.18.0848

### Düzeltildi
- Klasör yedeklemesinde "değişmedi, atlandı" kararı her dosyanın adına, boyutuna ve değiştirilme tarihine bakarak veriliyor; dosyalar yine açılmıyor ve sıkıştırılmıyor. Önceden yalnızca dosya sayısı, toplam boyut ve en yeni tarih karşılaştırılıyordu: dosya adını değiştirmek, dosyayı başka alt klasöre taşımak ya da eski tarihli aynı boyutta bir dosyayla yer değiştirmek fark edilmiyor, proje yedeklenmiyordu
- Güncellemeden sonraki ilk çalışmada projeler baştan yedeklenmiyor: önceki sürümün kaydı tutuyorsa proje bir kez değişmedi sayılıyor ve kayıt yeni biçime çevriliyor

## 2026.12.18.0823

### Düzeltildi
- "Yedek gecikti" alarmı, işte girilen süre işin çalışma aralığından kısaysa zamanlamaya göre hesaplanıyor (günlük işte 30 saat). Önceden örneğin günde bir çalışan işte 2 saat yazılıysa, yedek başarıyla alınsa bile her gece alarm çıkıyordu
- Disk alanı alarmı yedek sürerken o işin kullandığı disklerde açılmıyor ve kapanmıyor; karar yedek bitince veriliyor. Önceden yedeğin kendi ara dosyaları boş alanı azaltırken ölçülüyor ve yanlış alarm çıkıyordu
- Yerel hedef diskte, eski yedeklerin saklama kuralıyla silineceği hesaba katılıyor: hata ancak eski yedekler silindikten sonra da yeni yedek sığmıyorsa veriliyor. Önceden bütün çalışmanın iki katı boş alan aranıyordu
- Geçici klasör ve SQL Server yedek klasörü için, aynı anda duran en büyük iki yedek dosyası kadar yer (%10 payla) aranıyor. Önceden bütün çalışmanın iki katı aranıyordu; çok veritabanlı işte bu, gerekmeyen onlarca GB demekti
- SQL Server'ın logu kısa süre OLDEST_PAGE beklemesiyle dolu göstermesi sorun sayılmıyor; bir sonraki checkpoint'te kendiliğinden boşalıyor. Önceden gece yedeği bu yüzden "uyarı" ile bitebiliyordu
- Durdurulan yedekte tar.xz, tar.gz gibi biçimlerin yarım arşivi geçici klasörde kalmıyor: sıkıştırıcının kapanması bekleniyor, dosya kilitliyse silme yeniden deneniyor

## 2026.12.17.1031

### Eklendi
- Akşam ön kontrolü: program her gün 18:00'de, önümüzdeki 24 saatte çalışacak günlük ve haftalık işlerin yedek almasını engelleyecek sorunları arıyor. SQL Server bağlantısına, yedekleme yetkisine, Always On durumuna, log doluluğuna, kaynak ve yedek klasörlerine, hedefe yazılabildiğine ve Windows görevine bakıyor. Bulduklarını Sorunlar'a yazıyor, e-posta açıksa tek e-postada bildiriyor; giderilen sorunun kaydı kendiliğinden kapanıyor. Hiçbir yedeği durdurmuyor. Saati Ayarlar sayfasından değiştirilebiliyor, kapatılabiliyor ya da "Şimdi kontrol et" ile hemen çalıştırılabiliyor
- Büyüyemeyen log dosyası %70 dolunca ön kontrolde uyarı veriliyor. Önceden uyarı %90'da çıkıyordu

### Değişti
- Disk doluluk tahmini, günlük ve haftalık işlerde son başarılı yedek 7 günlük ortalamadan büyükse onu esas alıyor. Önceden yedekler büyüyünce tahmin günlerce geride kalıyordu

## 2026.12.17.0939

### Eklendi
- Ayarlar sayfasında "Sunucu yükü" bölümü. "En fazla kullanılacak çekirdek" sınırı sıkıştırma, doğrulama ve programın kendi işleri için geçerli; aynı anda çalışan işlerin toplamı bu sınırı aşmıyor. SQL Server kurulu bilgisayarda varsayılan 2, diğerlerinde sınır yok
- Mesai koruması (isteğe bağlı, varsayılan kapalı): belirlenen saatlerde zamanlanmış ya da kaçırılmış yedek kendiliğinden başlamıyor, mesai bitince başlıyor. Ertelenen iş kartta, Pano'da ve Sorunlar'da görünüyor. Elle başlatırken soruluyor ama engellenmiyor; SQL log yedekleri ertelenmiyor
- Hiç yedek alamadan hatayla biten günlük ve haftalık iş, saatinden sonraki altı saat içinde en çok iki kez kendiliğinden yeniden deneniyor

### Değişti
- SQL Server kurulu bilgisayarda yedek süreci ve sıkıştırma araçları en düşük öncelikle çalışıyor ve SQL yedeği her zaman sunucuda sıkıştırılarak alınıyor (Express sürümü hariç). Önceden sunucuda sıkıştırma yalnızca düşük etki modunda yapılıyordu

### Düzeltildi
- SQL Server'ın sıkıştırdığı yedekler yeniden sıkıştırılmıyor: 7z, zip ve rar arşivine olduğu gibi konuyor, diğer biçimlerde en hızlı seviye kullanılıyor. Önceden seçilen seviyeyle yeniden sıkıştırılıyor, sunucunun işlemcisi dakikalarca doluyor ve dosya neredeyse hiç küçülmüyordu
- Bir hedefin, veritabanının ya da eski yedek silme işleminin hatası çalışmanın kalanını durdurmuyor; geçici hatayla alınamayan veritabanları çalışmanın sonunda bir kez daha deneniyor
- Hedefe gönderilemeyen log yedeği silinmiyor, sonraki çalışmada gönderiliyor. Önceden log zincirinde boşluk kalabiliyordu

## 2026.12.17.0843

### Eklendi
- SQL Server yanıt vermediğinde o an sunucuda çalışan işlemler, ne kadar süredir çalıştıkları ve neyin neyi engellediği günlüğe yazılıyor

### Düzeltildi
- İş başladığında SQL Server meşgulse ya da kısa süre ulaşılamıyorsa yedek iptal edilmiyor, yeniden deneniyor: günlük ve haftalık işler yarım saatten uzun süre, sık çalışan ve elle başlatılan işler yaklaşık bir buçuk dakika bekliyor. Önceden 30 saniye yanıt alınamayınca bütün yedek bırakılıyordu
- SQL Server yanıt vermediğinde hata iletisi Türkçe ve Sorunlar sayfası ne yapılacağını söylüyor

## 2026.12.16.1343

### Eklendi
- Hedef disk 7 gün içinde dolacaksa Sorunlar'a önceden uyarı düşüyor ve e-posta bildirimi açıksa e-posta gidiyor. Uyarı, diskin dolmaması için en çok kaç günlük yedek saklanabileceğini de söylüyor

### Düzeltildi
- Disk doluluk tahmini saklama kuralını hesaba katıyor: silinecek eski yedekler düşülüyor, aynı diske yazan bütün zamanlanmış işler birlikte sayılıyor ve en dolu anda ne kadar yer kalacağı yazıyor. Önceden eski yedeklerin hiç silinmediği varsayılıyor, dolmayacak disk için de "3 gün sonra dolar" deniyordu

## 2026.12.16.1332

### Eklendi
- Veritabanları sekmesinde "Yenile" düğmesi ve son okuma saati: boyutlar, log dolulukları, yapılması gerekenler ve toplu komutlar pencere kapatılmadan sunucudan yeniden okunuyor. Açık ayrıntı ve kaydırma konumu korunuyor; sunucuya ulaşılamazsa nedeni yazıyor ve eski bilgi ekranda kalıyor

## 2026.12.16.1101

### Eklendi
- Veritabanları sekmesinde "Komutların tümü" alanı: bütün veritabanlarının düzeltme komutları türüne göre (ayar düzeltmeleri, log küçültme, CHECKDB) seçilip tek betik olarak kopyalanıyor ve SSMS'te bir kez çalıştırılıyor. Biri hata verirse diğerleri devam ediyor

### Düzeltildi
- Log dosyası küçültme önerisi dosyanın boyutuna göre hesaplanıyor. Önceden 4 GB'tan küçük dosyaya da 4 GB öneriliyordu ve komut işe yaramıyordu. 2 GB'tan küçük log dosyaları için öneri çıkmıyor

## 2026.12.16.0822

### Eklendi
- İş penceresi, "Bu süre içinde başarılı yedek alınmazsa uyar" süresi işin çalışma aralığından kısaysa kaydederken uyarıyor ve süreyi zamanlamaya göre ayarlamayı öneriyor. Örneğin günde bir çalışan işte 2 saat yazılırsa, yedek sorunsuz alınsa bile her gün "Yedek gecikti" hatası çıkıyordu

## 2026.12.16.0811

### Düzeltildi
- Sıkıştırma ve arşiv doğrulama artık her işte düşük öncelikle çalışıyor: SQL Server ya da başka bir program işlemci istediğinde yedekleme geri çekiliyor. Önceden bu yalnızca düşük etki modunda geçerliydi
- Düşük etki modu arşiv doğrulamasını da sınırlıyor (çekirdeklerin sekizde biri). Önceden yalnızca sıkıştırma sınırlanıyor, aynı anda süren doğrulama bütün çekirdekleri kullanabiliyordu
- "Aşırı CPU kullanımı" ve "normale döndü" satırları günlüğü doldurmuyor; her kaynak için çalışma başına bir kez yazılıyor. Ortalama ve en yüksek değerler çalışma sonundaki özette

## 2026.12.15.1501

### Eklendi
- Ayarlar → Tema listesinde yeni seçenek: "Antrasit". Antrasit zemin, koyu gri paneller, bal sarısı vurgu ve krem metin. Koyu ve Açık temalar değişmedi

### Düzeltildi
- Büyük yedekler disk ya da ağ paylaşımına gönderildikten sonra "gönderiliyor" adımında takılmış gibi görünüyordu. O sırada hedefteki kopya baştan sona geri okunup karşılaştırılıyor; bu artık ayrı bir adım olarak yazılıyor ve yüzdesi kartta ilerliyor
- Durdur, hedefteki kopya denetlenirken de hemen çalışıyor; önceden okumanın bitmesi bekleniyordu
- Gönderimden sonra yerel dosya gereksiz yere ikinci kez okunmuyor; parmak izi daha büyük parçalarla okunarak hesaplanıyor

## 2026.12.14.1729

### Düzeltildi
- İş ayrıntısı penceresinde "Adım adım" listesi, yedek sürerken artık 3 saniyede bir baştan çizilmiyor. Ekran titremiyor; açtığınız öğeler açık, kaydırma konumu yerinde kalıyor. Yalnızca yeni adım gelen öğe yenileniyor, süren öğede süre yazıları yerinde güncelleniyor

## 2026.12.14.1634

### Eklendi
- SQL işinin "Veritabanları" sekmesinde "Yedekleme planı öner (tam + fark + log)": veritabanlarını kurtarma moduna ve Always On üyeliğine göre inceler, her biri için düzen ve nedenini gösterir. Üç adım düğmesi hazır doldurulmuş iş pencerelerini açar: tam yedek haftada bir, fark yedeği diğer günler, tam kurtarma modundakiler için 15 dakikada bir log. Kaydetmeden hiçbir iş değişmez ya da kurulmaz
- Tam, fark ve log işleri aynı hedef klasöre yazar; geri yüklemede tam + fark + log zinciri kendiliğinden birleşir
- Always On: plan, tam ve fark işlerini bağlanılan (birincil) replikada alınacak şekilde ayarlar; log yedeği her replikada alınabilir

### Değişti
- SQL Server işlerinde saklama kuralı artık yalnızca işin kendi türündeki yedeklere (tam, fark ya da log) uygulanır. Aynı klasöre yazan başka türde bir işin yedeklerine dokunmaz

## 2026.12.14.1541

### Düzeltildi
- Hedef disk dolunca eski yedekler hiç silinmiyordu: saklama kuralı yalnızca başarılı gönderimden sonra çalıştığı için dolu disk kendi kendine boşalmıyor, her gece bütün yedekler başarısız oluyordu. Süresi geçen yedekler artık yeni yedek alınmadan önce silinir; her öğenin en yeni yedeği yine korunur
- Zorla durdurulan ya da çöken çalışmalardan kalan ara SQL yedek dosyaları (.bak, .trn) çalışma klasöründe kalıp diski dolduruyordu. Artık iş başında silinir; yalnızca bu işin veritabanlarına ait ve 12 saatten eski dosyalara dokunulur
- "Hedef diskte yer kalmazsa en eski yedekleri sırayla sil" seçeneği yalnızca gönderimden önce çalışıyordu. SQL yedeği hedefle aynı diske yazılıyorsa artık yedek yazılmadan önce de yer açılır

## 2026.12.11.1113

### Eklendi
- Ana panoda Always On kartı: aktif (birincil) ve pasif (ikincil) düğümler arasında veri akış yönünde kayan çizgili şema; her bağlantıda senkron ya da asenkron kip, eşitleme durumu ve gecikme; veritabanı başına eşitleme etiketi; en önemli sorunlar
- Ana panoda veritabanları kartı: toplam veri, log ve günlük büyüme ile dikkat isteyen veritabanları. İki kart da pano açıkken dakikada bir yenilenir ve sunucudan yalnızca okur
- Ana panoda iş çizelgesi: bugünün zaman çizgisinde her işin ne zaman çalıştığı, ne kadar sürdüğü, nasıl bittiği ve sıradaki başlangıcı
- İş ayrıntısı penceresi "Pano" sekmesiyle açılır: son durum, son başarılı yedek, başarı oranı, ortalama süre ve boyut, son 14 günde gönderilen veri ve son 20 çalışmanın süre grafikleri. İş çalışıyorsa pencere "Adım adım" ile açılır

## 2026.12.11.0936

### Eklendi
- "Veritabanları" sekmesinde sağlık denetimi: log dolu ya da büyüyemiyor, log ve tam yedek eksikliği, DBCC CHECKDB, AUTO_SHRINK ve AUTO_CLOSE, sayfa doğrulama, dosya büyümesi ve üst sınırı, büyüme alanının kaç günde biteceği. Her bulgu ne yapılacağını yazar ve hazır SQL komutunu kopyalatır. Sunucuya hiçbir şey kurmaz, yalnızca okur
- Veritabanı kartına tıklanınca ayrıntı açılır: dosyaların boyutu, üst sınırı, büyüme adımı ve diskteki boş alan; son tam yedek, log yedeği ve CHECKDB tarihleri; o veritabanının yapılacakları
- Log dosyası log yedeği alınmadığı için büyüyen veritabanları için "Log yedeği işi oluştur" düğmesi: yalnızca etkilenen veritabanlarıyla, 15 dakikada bir çalışan hazır bir iş penceresi açar; kaydetmeden kurulmaz
- Always On kuralları: AG veritabanında SIMPLE moda geçiş önerilmez; yedek başka replikada alınıyor olabileceği için log uyarısı yalnızca log gerçekten log yedeği bekliyorsa çıkar; ikincil replika gerideyse replikanın eşitlenmesi önerilir

## 2026.12.11.0826

### Eklendi
- SQL Server işlerinin iş ayrıntısında "Veritabanları" sekmesi: her veritabanının veri ve log dosyası boyutu silindirlerle, log doluluğu ve günlük büyüme hızı çubukla gösterilir. Log %90 ve üzeri doluysa kırmızı görünür
- Günlük büyüme SQL Server yedek geçmişinden (son 60 günün ilk ve son tam yedeği) hesaplanır; üstte toplam veri, toplam log ve toplam günlük büyüme yazar

## 2026.12.11.0810

### Eklendi
- İş seçeneği "Hedef diskte yer kalmazsa en eski yedekleri sırayla sil" (varsayılan kapalı; yerel disk ve ağ sürücüsü hedeflerinde): yeni yedek sığana kadar işin en eski yedekleri silinir. Her veritabanının ya da klasörün en yeni yedeği hiçbir zaman silinmez
- İş ayrıntısında hata veren adımın altında çözüm yazar ve "Hatayı kopyala" ile kopyalanan metne eklenir; işlem günlüğü dolu hatasında çalıştırılacak BACKUP LOG komutu hazır gelir
- İş ayrıntısında yerel hedef diskin boş alanı, günde yazılan ortalama miktar ve bu hızla kaç gün sonra dolacağı gösterilir; bir sonraki yedeğe yer yetmiyorsa kırmızı uyarır

## 2026.12.10.0947

### Düzeltildi
- İşlem günlüğü dolu görünen ama dosyası büyüyebilen veritabanları artık atlanmaz: yedekleri alınır ve düzenli log yedeği için uyarılır. Yedek yalnızca günlük dolu ve dosya büyüyemiyorsa (büyüme kapalı, üst sınırda ya da diskte yer yok) başlatılmaz

## 2026.12.10.0933

### Eklendi
- İş ayrıntısında hata veren adımın altında "Hatayı kopyala" düğmesi: iş adı, öğe, saat ve hata metninin tamamı panoya kopyalanır
- İş ayrıntısındaki her adım sağ tıklayıp "Kopyala" ile kopyalanabilir

## 2026.12.10.0847

### Düzeltildi
- SQL işlerinde kartta ad ve yüzde karışmaz: sıkıştırma sürerken alınan sıradaki veritabanı yedeği alt satırda, sıkıştırma ana göstergede görünür
- Zorla durdurulan işin notu iş ayrıntısının "Adım adım" sekmesinde kendi adımı olarak görünür; önceki adımın metnine eklenmez
- Durdur isteği iş tam biterken gelirse süreç çökmez

## 2026.12.10.0802

### Değişti
- SQL Server işlerinde veritabanları büyükten küçüğe yedeklenir: en büyük yedeğin uzun süren gönderimi işin başında başlar ve diğerleri sıkıştırılırken arka planda sürer; işin sonuna saatler eklemez. Sıra günlüğe yazılır
- Bir veritabanının yedeği sıkıştırılırken sıradaki veritabanının SQL yedeği alınır; SQL Server ile 7-Zip birbirini beklemez. Aynı anda en çok bir SQL yedeği ve bir sıkıştırma çalışır; geçici klasörde aynı anda iki yedek dosyası bulunabilir

## 2026.12.09.0836

### Eklendi
- **Durdur her durumda durdurur:** Durdurma isteği oturum kapalıyken çalışan işe de ulaşır. İş 90 saniye içinde durmazsa (ör. yanıt vermeyen bir ağ diskine yazarken takıldıysa) 7-Zip/WinRAR süreçleri ve iş zorla sonlandırılır; çalışma "İptal" olarak kapatılır ve nedeni günlüğe yazılır
- **Adım adım iş ayrıntısı:** Karta tıklayınca açılan pencerede seçilen çalışmanın her veritabanı ve klasörü ayrı satırda görünür: başlangıç ve bitiş saati, süre, durum (Tamam, Hata, Atlandı, Sürüyor, Yarım kaldı) ve her adımın saati ile ne kadar sürdüğü. Ayrıca çalışma günlüğünün tamamı, hedefe gönderilen yedekler ve işin bütün ayarları. Eski çalışmalar seçilebilir; çalışan iş 3 saniyede bir yenilenir

### Değişti
- Kalan süre işin tamamı için gösterilir: işin son çalışmalarının olağan süresinden, geçmiş yoksa tamamlanan adımların hızından hesaplanır. Kartta "Bu iş genelde ... sürer" yazar; olağan süre aşılınca kalan süre yerine "Gecikiyor" görünür

## 2026.12.09.0820

### Eklendi
- **Dolu işlem günlüğü denetimi:** SQL Server işi başlarken her veritabanının işlem günlüğü doluluğu okunur. Günlük %99 ve üstünde doluysa o veritabanının tam/fark yedeği hiç başlatılmaz, hata hemen bildirilir; SQL Server bu durumda yedeği saatlerce bekletip sonunda hata veriyordu ve diğer veritabanları da bekliyordu. %90 üstünde ve boşaltılamıyorsa (ör. log yedeği alınmıyorsa) iş uyarılı biter. Log yedeği işleri hiç engellenmez

### Değişti
- Sorunlar sayfasında uzun SQL Server iletileri kısa Türkçe özetle görünür; iletinin tamamı üzerine gelince ve açıklama kutusunda okunur. Dolu işlem günlüğü için ne yapılacağı Türkçe anlatılır
## 2026.12.08.1135

### Eklendi
- **Yan menü rozetleri:** Klasör/SQL Yedekleme ve Eşitleme satırlarında iş sayısı görünür; çalışan iş varsa yeşil, son çalışması başarısız iş varsa kırmızıdır. Pano'da çalışan iş sayısı, Sorunlar'da açık sorun sayısı (hata kırmızı, uyarı turuncu), Hakkında'da yeni sürüm rozeti çıkar
- **Gruplar yan menüde:** Birden fazla grubu olan bölümün altında gruplar kendi iş sayılarıyla listelenir; gruba tıklayınca sayfa açılır ve o grubun başına kayar
## 2026.12.08.1120

### Eklendi
- **Oturum kapalıyken yedek:** Ayarlar → Zamanlanmış yedekler bölümünde Windows parolası girilirse zamanlanmış işler, koruma ve sağlık görevleri oturum kapalıyken de çalışır. Parola bu bilgisayarda şifreli saklanır, ayar yedeğine girmez. Windows parolası değişip görevler başlatılamazsa program açılışta uyarır ve Sorunlar'a ekler
- **Sürüm bilgisi:** Pencere başlığında kullanılan sürüm görünür. GitHub'da daha yeni sürüm varsa başlıkta ve Hakkında sayfasında belirtilir

### Değişti
- Veritabanı listesi yenilendi: satırlar üst üste binmez, Always On rolü (Birincil/İkincil) ve eşitleme sorunu renkli etiketlerle sağda görünür, seçili veritabanı sayısı gösterilir
- Sol menü daha sıkı
## 2026.12.08.0842

### Eklendi
- **Kaynak izleme:** Çalışan her iş 5 saniyede bir sistem CPU'su, Backup360 ve araçlarının CPU payı, GPU, bellek ve disk hızını ölçer. Değerler panodaki canlı kartta görünür; %75 üstü turuncu, %90 üstü kırmızıdır. %90 üstü 15 saniye sürerse kartta "Aşırı CPU/GPU" etiketi çıkar ve başlangıcı ile bitişi iş günlüğüne yazılır. İş sonunda ortalama ve en yüksek değerler günlüğe eklenir, ölçümler çalışma kaydıyla saklanır
- **Disk alanı denetimi:** Her işin başında ve koruma görevinde yedeğin yazıldığı diskler (geçici klasör, SQL Server yedek klasörü, yerel hedefler) denetlenir. Boş alan son yedeklerin iki katından azsa "yer yetersiz", 5 GB ya da %10'un altındaysa "dolmak üzere" olarak Sorunlar'a düşer ve e-posta bir kez gider; alan açılınca kendiliğinden kapanır. Yedek bu yüzden durdurulmaz
- **Güncelleyen kurulum:** Kurulum, zamanlanmış görevlerin kullandığı ya da önceden kurulmuş Backup360'ı bulur ve o klasörü yerinde günceller; işler, hedefler ve geçmiş korunur. Yedek çalışırken kurulum durur. Güncellemeden önce eski exe'nin ve ayar veritabanının kopyası alınır

### Değişti
- Veritabanı listesi sıklaştırıldı: aynı alanda üç kat fazla veritabanı görünür, Always On bilgisi soluk yazılır
- Yeni SQL işinde "geri yükleyerek sına" kapalı gelir. Kapalıyken de her yedek CHECKSUM, RESTORE VERIFYONLY ve arşiv denetimiyle sınanır; bu ekranda açıklanır
## 2026.12.07.1543

### Eklendi
- **Düşük etki modu:** İşin Sıkıştırma sekmesindeki yeni seçenekle sıkıştırma (7-Zip, WinRAR) normalin altında öncelikle ve işlemci çekirdeklerinin yarısıyla çalışır; makine boştayken tam hızla sürer, SQL Server ya da kullanıcılar işlemci isteyince geri çekilir. SQL Server yedeği sunucuda sıkıştırılarak alınır, diske birkaç kat az yazılır (Express sürümü desteklemez, günlükte belirtilir). Always On ikincil replikasından alınan her yedekten sonra uygulanmayı bekleyen günlük (redo kuyruğu) yazılır; 1 GB'ı aşarsa iş uyarıyla biter. Mevcut işlerde kapalıdır
## 2026.12.07.1009

### Eklendi
- **Always On sağlığı:** Yedek Sağlığı sayfası, SQL Server işlerinin sunucularındaki Always On gruplarını gösterir: her veritabanı replikasının rolü, eşitleme durumu, gönderme/yineleme kuyrukları ve birincile göre gecikmesi. Grup ya da replika sağlıksız veya kopuksa, veri taşıma askıya alınmışsa, ikincil eşitlenmiyorsa, senkron replika otomatik yük devretmeye hazır değilse, kuyruklar büyümüşse ya da ikincil 5 dakikadan fazla gerideyse bildirilir. Her SQL yedeğinin başında bu durum günlüğe yazılır; sorun varsa yedek alınır ama uyarılı biter. Hiçbir ayar değiştirilmez

## 2026.12.07.0953

### Eklendi
- **Koruma kuralı panosu (3-2-1-1-0):** Yedek Sağlığı sayfasında her iş için 3 kopya, 2 ortam, 1 dışarıda, 1 değiştirilemez ve 0 hata kuralları, şifreleme ve son başarılı yedek tek tabloda gösterilir; eksik kurallar için ne yapılacağı yazılır
- **Ayar yedeği:** İşler, hedefler, zamanlamalar, geçmiş ve parolalar her gün kurtarma parolasıyla (AES-256) şifrelenip seçilen klasöre ve hedeflere gönderilir. Ayarlar sayfasındaki "Ayar yedeğinden geri yükle" ile program yeni bir bilgisayarda tüm işleri, hedefleri ve parolalarıyla geri gelir. Ayar yedeği alınamazsa Sorunlar'a düşer ve e-posta gider

## 2026.12.07.0922

### Eklendi
- **Değiştirilemez yedek (S3 Object Lock):** S3 hedefinde "kaç gün silinemesin" süresi ve kilit türü (Governance / Compliance) seçilebilir. Her yedek bu süre boyunca değiştirilemez ve silinemez; fidye yazılımı ya da çalınan erişim anahtarı da silemez. Bucket'ta Object Lock açık değilse bağlantı testi bunu açıkça bildirir
- **Yedek gecikti alarmı:** Bir iş beklenen sürede başarılı yedek alamazsa Sorunlar'a hata düşer ve e-posta bildirimi açıksa e-posta gider. Süre zamanlamadan hesaplanır (günlük işte 30 saat) ya da işte elle girilir; alarm iş başına kapatılabilir. İş yeniden başarıyla bitince alarm kendiliğinden kapanır

### Değişti
- Koruma görevi fidye yazılımı koruması kapalıyken de çalışır; önceden koruma kapatılınca kaçırılan yedekleri başlatma da dururdu

## 2026.12.07.0846

### Düzeltildi
- **Veritabanı salt okunur açılınca yedeğin hatalı bitmesi:** Başka bir araç (ör. program klasörünü sıkıştıran bir yedekleme betiği) veritabanı dosyasını o anda tuttuğunda yedek `attempt to write a readonly database` hatasıyla bitiyordu. Artık dosya bırakılana kadar en çok 2 dakika beklenip yeniden denenir

## 2026.12.03.0929

### Düzeltildi
- **Geçici klasörde biriken dosyalar:** Fark yedeği, `.git` nesneleri gibi salt okunur dosyaları geçici klasöre kopyalıyor; iş bitince bunlar silinemediği için her çalışmanın geçici klasörü geride kalıyordu. Artık silinir; önceki sürümlerin bıraktığı kalıntılar da ilk yedekte kendiliğinden temizlenir
- Fark yedeğinden geri yüklemede salt okunur dosyanın üzerine yazılamıyor ya da silinmesi gereken salt okunur dosya silinemiyordu
- Yerel klasör hedefinde, içinde salt okunur dosya olan eski yedek klasörü silinemiyordu

## 2026.12.03.0920

### Düzeltildi
- Bilgisayar açılınca kaçırılan yedeği ya da denetimi Windows başlattığında günlükte ve Geçmiş'te "zamanlayıcı tarafından başlatıldı" yazıyordu. Saatinden 10 dakikadan fazla sonra başlayan çalışma artık "kaçırılan zamanlamanın telafisi" olarak görünür

## 2026.11.30.1312

### Düzeltildi
- **Silinmiş yedek her denetimde yeniden bildiriliyordu:** Hedefte bulunamayan bir yedeğin sorunu Sorunlar sayfasında çözüldü işaretlense de sonraki denetim aynı sorunu yeniden açıyordu. Artık çözüldü işaretlenince yedeğin kaydı da kaldırılır ve denetim bir daha bildirmez. Dosya sonradan hedefe geri konursa yeniden kayda alınır. Bozuk yedekler bu kapsamda değildir
- Yedek Sağlığı sayfasında "Kayıpları listeden kaldır" düğmesi bu yedeklerin açık sorunlarını da kapatır
- Bu sorunun öneri metni, yedeği bilerek sildiyseniz ya da proje artık yoksa ne yapmanız gerektiğini söyler

## 2026.11.24.1409

### Değişti
- **Yarıda kalan yedek kaldığı yerden sürer:** Bilgisayar kapanınca ya da iş kesilince yarım kalan yedek artık yalnızca zamanlanmış çalışmalarda değil, elle başlatılan ve zamanlanmamış işlerde de koruma görevi tarafından yeniden başlatılır. "Yalnızca değişenler" açıksa önceki çalışmada tamamlanan öğeler atlanır, iş kaldığı yerden devam eder. Kesinti 7 günden eskiyse ya da iş üst üste üç kez kesildiyse sürdürülmez
- Art arda kesinti sayısına artık başarılı çalışmalar da dahil edilmiyor; daha önce birkaç başarılı çalışmadan sonra kesilen iş yanlışlıkla sürdürülmeyebiliyordu
## 2026.11.24.0841

### Düzeltildi
- Hata iletilerinde hedefin adı iki kez yazılıyordu ("GOOGLE_OMER: GOOGLE_OMER: …"); artık bir kez yazılır
- Günlükteki "eski yedek silindi" ve "eski klasör silindi" satırları iş klasörünü de gösterir; yol artık yedeğin gerçek konumudur

## 2026.11.23.1019

### Eklendi
- **Tam + fark yedeği:** Sıkıştırılmış yedeklerde iş ayarlarından açılabilir. İlk çalışmada tam yedek alınır; sonraki çalışmalarda yalnızca yeni ve değişen dosyalar ile silinenlerin listesi alınır. Belirlenen gün sayısında bir (varsayılan 7) yeniden tam yedek alınır. Dayanılacak tam yedek silinmişse fark alınmaz, tam yedek alınır. Geri yüklemede fark seçildiğinde tam yedek ve fark birlikte açılır ve dosyalar o günkü hâline getirilir
- **Aynı günde tek yedek:** Açıksa gün içinde alınan önceki yedek, yenisi tamamlanınca silinir. "Şu kadar günden eskileri sil" ayarıyla birlikte günlük yedeklerin birikmesini önler
- **Çalışma günlüğü:** Her çalışmanın ayrı günlük dosyası tutulur. Geçmiş sayfasında bir satıra çift tıklayınca renkli günlük penceresi açılır. Günlük işi kimin başlattığını (kullanıcı, zamanlayıcı, telafi) ve bir özet satırını içerir
- **Yedek sürerken uyku engellenir:** Yedek ve denetim sürerken bilgisayar boşta uykuya geçmez
- Zamanlanmış saatte başlayıp kapanış ya da uyku yüzünden yarıda kalan iş, açılışta koruma görevi tarafından sürdürülür; art arda üç kez yarıda kalırsa denenmez
- Bilgisayar kapalıyken kaçan haftalık yedek denetimi de telafi edilir

### Düzeltildi
- **Denetimde yanlış "yedek bozuk" alarmı:** Saklama süresi dolduğu için silinmiş eski yedekler "eksik" sayılıp "yedek bozuk" alarmı veriyordu. Artık saklama süresini aşmış ve daha yeni yedeği olan dosyaların kayıtları kendiliğinden kaldırılır; bir fark yedeğinin dayandığı tam yedek hiçbir zaman bu kapsamda değildir. Gerçekten eksik olan yedek "bozuk" değil "uyarı" olarak bildirilir
- Silinmiş ve hiçbir işin kullanmadığı hedeflerin eski kayıtları denetimde temizlenir
- **Uykuda art arda hata:** Uyku ya da kapanış sırasında Windows'un sonlandırdığı 7-Zip her öğe için ayrı hata yazıyordu; çalışma artık tek satırla "yarıda kesildi" olarak kaydedilir, tamamlanan yedekler korunur
- Okunamayan özel dosyalar (yuva/socket) "yedeklenemedi" uyarısı üretmez
- Birebir gönderim ve eşitleme, kullanmadıkları geçici klasör için uyarı yazmaz

## 2026.11.16.1232

### Eklendi
- **Kaçan yedek telafi edilir:** Bilgisayar kapalı ya da uykudayken saati geçen günlük ve haftalık işler, bilgisayar açıldıktan sonra koruma görevi tarafından başlatılır. Zamanlama kaydedilmeden önceki saatler için iş başlatılmaz

### Düzeltildi
- **Yedeği silinmiş klasör yeniden alınır:** "Yalnızca değişenler" açıkken değişmeyen klasör, yerel hedefteki yedeği silinmiş olsa bile atlanıyor ve yedeksiz kalıyordu
- **Çalışma klasörü gönderilmez:** Yedek deposunun kendisi buluta gönderildiğinde uygulamanın geçici çalışma klasörü de taranıyor, iş "dosya bulunamadı" hatasıyla bitiyordu
- Listelendikten sonra kaynaktan silinen dosya gönderimi başarısız yapmaz; günlüğe "atlandı" diye yazılır
- Sıkıştırma sırasında kaynaktan silinen dosyalar (derleme çıktıları gibi) yüzlerce uyarı üretmez; günlüğe tek satır not düşülür
- Aynı anda çalışan işler günlük dosyasında birbirinin satırlarını ezmez

## 2026.11.13.1547

### Eklendi
- **Hatadan çözüme tek tık:** Pano'daki uyarı şeridi, durum kutusu ve iş kartlarındaki "Hata" etiketi Sorunlar sayfasını açar. Her sorun için ne yapılacağı yazar; "Çözüme git" ilgili sayfayı açar, "İşi yeniden çalıştır" işi başlatır

### Değişti
- **Klasör olarak yedekleme hızlandı:** Yerel klasöre ve ağ paylaşımına kopyalama Windows'un kendi kopyalamasıyla ve aynı anda 12 dosyayla yapılır; günlük dosyası her satırda yeniden açılmaz

### Düzeltildi
- **"Zamanlama kaydedilemedi" hatası:** Zamanlaması "Elle" olan iş her kaydedildiğinde boş iletili hata çıkıyordu; ayar kaydediliyor ama hata gösteriliyordu
- Uygulama kendi kilit dosyalarını yedekleyemediği için her çalışmada "uyarı" vermez
- Artık tekrarlamayan eski uyarılar, iş bir sonraki kez tamamlandığında Sorunlar'dan kendiliğinden kapanır
- Hariç tutulan klasörlerdeki değişiklik projeyi "değişmiş" saydırmaz; boşuna yeniden sıkıştırma yapılmaz
- İletisi boş gelen hatalar artık türüyle birlikte yazılır ve tam dökümü günlük dosyasına kaydedilir

## 2026.11.10.1600

### Değişti
- Pano yeniden düzenlendi: genel durum ve göstergeler tek satırda, iş durumu yalnızca dolu olanları gösteren etiketler halinde, grafik ve listeler daha sıkı

## 2026.11.10.1516

### Değişti: hedeflere doğrudan bağlantı
- **rclone kaldırıldı.** Google Drive, OneDrive, Dropbox, S3, SFTP, FTP, WebDAV, SMB ve klasör hedeflerine artık doğrudan kendi API'leri ve protokolleriyle bağlanılır; pakette aracı program yoktur
- **Tek tıkla giriş:** Kaydet'e basınca hesap onay sayfası kendiliğinden açılır. "Token al" düğmesi token'ı alıp alana yazar
- **Sayfa düğmeleri:** Client ID, uygulama kaydı ve erişim anahtarı için gereken sayfalar hedef ekranından açılır
- Google Drive, OneDrive ve Dropbox için kendi uygulama kimliğiniz gerekir (adımlar README'de)
- Hedef bilgileri veritabanında şifreli saklanır
- S3 hedefinde bucket, SMB hedefinde paylaşım adı ayrı alandır

### Yükseltme notu
- Önceki sürümde tanımlı bulut hedefleri (Google Drive dahil) **aynı adla yeniden tanımlanmalıdır**; işler değişmeden çalışır. Klasör hedefleri kendiliğinden aktarılır
- **Disk olarak bağlama (Z:) kaldırıldı**; bu özellik rclone'a bağlıydı

### Eklendi
- **Sorunlar sayfası:** Hatalar, uyarılar, yedeklenemeyen dosyalar ve buluta aktarılamayan öğeler gün gün listelenir; öğe sonradan başarıyla tamamlanınca kaydı kendiliğinden kapanır. Açık sorun varsa Pano uyarır
- Okunamayan (kilitli, izinsiz) dosyalar artık adıyla bildirilir
- **Yerel yedek ve buluta gönderim ayrı seçenekler:** İş yalnızca yerel klasöre, yalnızca buluta veya ikisine birden yedekleyebilir
- **Yeniden üretilebilen klasörleri atla:** İş ekranında tek tıkla `node_modules`, `.next`, `obj`, `.vs` gibi klasörler yedekten çıkarılır
- **Hazır Google bağlantısı:** Sürüme gömülü kimlik varsa kullanıcı Client ID girmeden "Kaydet ve giriş yap" ile bağlanır; indirilen kimlik dosyası kendiliğinden algılanır
- **Geçici klasör seçimi:** Sıkıştırma seçilen klasörde yapılır (Ayarlar)
- **Yerel yedek saklama:** Sıkıştırılmış yedekler geçici klasörde kalır, ayarlanan günden eskileri silinir; her öğenin en yeni kopyası korunur
- **Alt klasör yedekleri çalıştırma klasöründe:** Tüm arşivler `09-11-2026_17_10` biçimindeki tek klasöre yazılır
- Ana pencere tam ekran açılır

### Değişti
- Sıkıştırma ve gönderim birbirini beklemez; aynı anda iki arşiv gönderilir

### Düzeltildi
- **Yarıda kalan gönderim kaldığı bayttan sürer:** Google Drive'a büyük dosya gönderilirken bağlantı kopar ya da uygulama kapanırsa sonraki çalıştırma baştan başlamaz; yaklaşık 15 dakikaya kadar kesintide iş kendiliğinden bekleyip devam eder
- Pano daha kompakt: canlı işler yan yana, aşama şeridi ve yukarı kayan akış alanı animasyonlu
- Canlı kartlar tek düzende: altı sabit gösterge, saat:dakika:saniye süre biçimi, siyah üzerine yeşil akış alanı
- Yarıda kesilen yedek "çalışıyor" görünmeye devam etmez; yarım kalan arşiv yerel yedek klasörüne girmez ve kalıntıları temizlenir
- Bellek yetmediğinde 7-Zip hatası: Yedek iptal olmaz, daha az bellekle yeniden denenir

## 2026.11.09.1658

### Eklendi
- **Geri Yükle:** Tüm arşiv biçimleri, klasör yedekleri ve SQL Server, MySQL, PostgreSQL, Firebird, SQLite. Yedek önce doğrulanır, dosyalar yeni klasöre, veritabanları yeni adla açılır; SQL Server fark ve günlük yedeklerinde gereken zincir otomatik kurulur
- **Kartlarda gün bazlı özet:** Son 5 günün tarihi, saati, yedek adedi, boyutu ve durumu
- **Alt klasörleri ayrı gönderme:** Klasörün içindeki klasörler sırayla, ayrı arşiv ya da olduğu gibi gönderilir

## 2026.11.09.1611

### Eklendi
- **PostgreSQL ve Firebird** yedekleme
- **Fidye yazılımı koruması:** Şifrelenme belirtisi veya toplu değişimde yedek ve eşitleme durur, e-posta ve ekran uyarısı verilir
- **Yedek Sağlığı:** Hedefteki yedeklerin düzenli denetimi, eksik ve bozuk dosya bildirimi
- **Geri yükleme sınavı:** Yedek geçici veritabanına geri yüklenir, SQL Server'da `DBCC CHECKDB` çalışır
- **"Yedek bozuk" durumu:** Bozuk yedek gönderilmez, ayrı e-posta ve ekran uyarısı verilir
- SQL Server güvenlik uyarıları (`sa`, `xp_cmdshell`)
- SQL motor logoları, turuncu seçili menü, kartlarda hover efekti

### Önemli
Bu sürümde hazır Google bağlantısı yoktur. Google Drive için **kendi Client ID'nizi** girmeniz gerekir; adımlar README'de.

## 2026.11.09.1503

### Eklendi
- **Gelişmiş pano:** Günlük, haftalık ve aylık aktarım grafiği; geçerli iş durumu; en büyük ve en uzun süren işler
- **SQL Server taraması:** Bu bilgisayardaki ve yerel ağdaki örnekleri listeleme; varsayılan port 1433
- **Gün bazlı yedekte klasör yapısı:** İş / Tarih / Klasör / Alt klasörler
- **Daha hızlı aktarım:** Aynı anda 8 dosya
- Tablolarda ızgara görünümü, ekrana göre boyutlanan pencereler

### Düzeltildi
- Uygulama kapatıldığında sürecin görünmez halde açık kalması
- Paylaşılan ortak Google kimliği artık kullanılmıyor

### Önemli
Bu sürümde hazır Google bağlantısı yoktur. Google Drive için **kendi Client ID'nizi** girmeniz gerekir; adımlar README'de.

## 2026.11.09.1409

### Eklendi
- **WPF arayüz:** Windows 11 görünümü, koyu/açık tema, vurgu renkleri, gruplu yan menü
- **Ayrı bölümler:** Klasör Yedekleme, Klasör Eşitleme, SQL Yedekleme, SQL Eşitleme
- **Eşitleme:** Başka klasöre, NAS'a veya farklı PC'ye yalnızca farkları aktarma, "Farkları göster"
- **Bulut Gezgini:** İçeriği gezme, indirme, klasör oluşturma
- **Disk olarak bağlama:** Hedefi sürücü harfiyle bağlama (WinFsp gerekir)
- **Anlık takip:** Kartlarda sıkıştırma ve yükleme yüzdesi, o anki işlem, dosya dosya akış; Canlı Günlük sayfası
- **Hedef tanımlama:** Tarayıcı, token, anahtar veya şifre ile; SFTP, FTP, WebDAV, SMB, S3; bulut logoları
- **Klasör bazlı yedek varsayılan oldu;** sıkıştırma yalnızca seçilirse yapılır

### Düzeltildi
- Google Drive yedeklerinin "hata" ile bitmesi
- Türkçe karakterli dosya ve iş adlarının bozulması
- Kota hatasında sessizce sonsuz bekleme: artık hızlıca ve anlaşılır biçimde bildiriliyor

### Önemli
Google Drive için **kendi Client ID'niz gereklidir**; rclone'un ortak kimliği kota sınırına takılıyor. Adımlar README'de.

## İlk sürüm (2026.11.09.1153)

- **9 arşiv formatı:** 7z, zip, rar, tar, tar.gz, tar.bz2, tar.xz, tar.zst, wim; varsayılan olarak en yüksek sıkıştırma
- **Gönderim modları:** tek arşiv, alt klasörleri tarih bazlı gönderim (sıkıştırılmış veya klasör olarak), klasör eşitleme
- **Veritabanı yedeği:** SQL Server (Full, Differential, Log, Always On), MySQL/MariaDB, SQLite
- **Çoklu kaynak ve hedef:** Google Drive, OneDrive, Dropbox, yerel ve ağ klasörleri
- **Gün bazlı kurallar:** son N günde değişenleri gönderme, N günden eski yedekleri silme
- **Gruplar:** işleri gruplama ve grubu sırayla çalıştırma
- **Zamanlama:** Windows Görev Zamanlayıcı ile dakika, saat, gün ve hafta bazlı
- **Klasör taşıma:** yeni gelen dosyaları diğer klasöre otomatik taşıma
- **Canlı pano:** aşama animasyonu, hız, kalan süre, zamanlama geri sayımı
- **Bağlantı testi ve aktarım süresi hesabı**
- **Hatalarda SMTP e-posta bildirimi**
- Giriş ekranı, taşınabilir SQLite veritabanı, kurulum sihirbazı ve portable ZIP

Doğrulama: indirdiğiniz dosyaları `SHA256SUMS.txt` ile karşılaştırabilirsiniz.
