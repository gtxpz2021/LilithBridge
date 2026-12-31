# Dot-sourced by Test-AnswerObservation.ps1 -Feedback. -BeforeFeedback runs the same
# eight comparison fixtures against the prior assembly without assuming new members.
$paper='猜一猜这张纸晒得怎么样了？'
$reaction='这样有点无趣。'
$clarification='说的是我只能猜成品。我也想拿一角。'
$steps=@(
    @{user=$reaction;reply='你不喜欢我只笑一下？'},
    @{user=$clarification;reply='那你拿左边。'}
)
$now=@{later=@();live=$reaction}
$later=@{later=$steps;live='下一张呢？'}
$interrupted='前半句。后半句是未交付的秘密。'
$cases=@(
    @{name='ordinary-solo';mode='base';read='latest';Sequence=$now},
    @{name='question-solo';Sequence=$now},
    @{name='later-solo';Sequence=$later},
    @{name='later-bubble';frame='我先揭开给你看。';Sequence=$later},
    @{name='cancelled-bubble';frame=$interrupted;Unshown=$true;Sequence=$later},
    @{name='failed';Reject=$true;Sequence=$later},
    @{name='query-input';read='search';mode='base';Sequence=$later+@{search='猜一猜'}},
    @{name='query-reaction';read='search';mode='base';Sequence=$later+@{search='有点无趣'}}
)
if (!$BeforeFeedback) {
    $cases+=@(
        @{name='plain-failed';mode='base';read='latest';Reject=$true;Sequence=$now},
        @{name='plain-cancelled';mode='base';read='latest';frame=$interrupted;Unshown=$true;Sequence=$now},
        @{name='plain-speech';mode='base';read='search';frame='我先揭开给你看。';Sequence=$later+@{search='有点无趣'}},
        @{name='partial';frame=$interrupted;Partial=$true;Sequence=$later},
        @{name='small';Sequence=$later+@{limit=2}},
        @{name='cancel';mode='base';read='latest';Cancel=$true;Sequence=$now},
        @{name='off';mode='base';read='latest';Revoke=$true;Sequence=$now},
        @{name='revoke-during-read';mode='base';read='latest';Sequence=$now+@{revoke=$true}},
        @{name='withdraw-middle';Sequence=$later+@{withdraw=2}},
        @{name='withdraw-correction';Sequence=$later+@{withdraw=3}},
        @{name='other-topic';Sequence=@{live='刚才聊过什么？';later=@(@{user='电饭锅几点能好？';reply='看看面板？'})}},
        @{name='stop';Sequence=@{live='今晚呢？';later=@(@{user='今天不想碰纸了。';reply='嗯。'})}},
        @{name='intervening-smile';frame='我先揭开。';Sequence=@{live='下一张呢？';later=@(
            @{user=$reaction;reply='<emotion:emoji_smile_1>'},$steps[1])}},
        @{name='reopen';mode='base';read='latest';Restart=$true;Sequence=$now},
        @{name='legacy';Legacy=$true;Sequence=$later},
        @{name='before';Sequence=$later+@{continue='before'}},
        @{name='after';Sequence=$later+@{continue='after'}},
        @{name='repair';mode='base';read='search';words='修鞋铺叫什么来着？';frame='是南门那家？'
          Sequence=@{live='还记得吗？';search='修拉链';later=@(
              @{user='我说的是修拉链的。';reply='东门那家？'},
              @{user='对，招牌上是针脚两个字。';reply='针脚。'})}}
    )
}
$results=[ordered]@{}
foreach ($item in $cases) {
    $name=$item.name
    if (!$item.Contains('words')) { $item.words=$paper }
    $case=Invoke-Observation @item
    $s=$case.Scene
    $results[$name]=$s
    if ($BeforeFeedback) { continue }
    if ($name -eq 'later-solo') {
        $tail=$case.Packets[$case.Turns[-1].Start].messages
        Assert-Case ($tail[4].role -ceq 'user' -and $tail[4].content -ceq $paper -and $tail[5].role -ceq 'user' -and
            $tail[5].content -ceq $reaction -and $tail[6].content -ceq $steps[0].reply) 'merged two separate submissions'
        if ($ShimPath) {
            Assert-Case ($tail[1].content.Contains('内容同「后接第4条」') -and $tail[1].content.Contains('内容同「后接第5条」')) 'B1 locator drift'
        }
    }
    if ($name -in 'before','after') {
        $results["$name-following"]=$case.Following
        $serial=$case.Following|ConvertTo-Json -Compress -Depth 64
        Assert-Case ($serial -notmatch '我说够了|只向游戏提交了|未交付的秘密') "$name private evidence crossed into speech"
        Assert-Case ($serial.Contains($(if($name -eq 'before'){'在窗边。'}else{'那你拿左边。'}))) "$name continuation wrong"
    }
    $receipt=$s|ConvertTo-Json -Depth 32 -Compress
    $sent=$case.Packets[$case.Turns[-1].Start].messages|ConvertTo-Json -Depth 64 -Compress
    Assert-Case ($sent -notmatch '只向游戏提交了表情|我说够了|未交付的秘密') "$name unsolicited receipt"
    Assert-Case ($receipt -notmatch '未交付的秘密|满意度|永久偏好') "$name inferred outcome or leaked draft"
    if ($name -in 'cancel','off','reopen') {
        Assert-Case ($s.status -ne 'ok') "$name substituted an older exchange"
        continue
    }
    Assert-Case ($s.status -ceq 'ok') "$name lookup failed"
    if ($item['mode'] -eq 'base') {
        Assert-Case (!$s.Contains('你留给自己的问题')) "$name injected private question"
    }
    if ($name -in 'ordinary-solo','question-solo','plain-failed','plain-cancelled') {
        Assert-Case ($s['那时对方说'].原话 -ceq $paper -and $s.Contains('接下去') -and !$receipt.Contains($reaction)) "$name live input duplicated"
    }
    if ($name -in 'later-solo','later-bubble','cancelled-bubble','failed','query-input','partial','legacy','intervening-smile') {
        Assert-Case ($s['紧接着对方说'].原话 -ceq $reaction -and $s['再后来对方说'].原话 -ceq $clarification) "$name missed later correction"
    }
    if ($name -in 'ordinary-solo','later-solo','query-input') {
        Assert-Case ($s['程序处理'].Contains('只向游戏提交了表情') -and !$s.Contains('你当时在气泡里说')) "$name silent focus confused with later speech"
    }
    if ($name -in 'failed','plain-failed') { Assert-Case ($s['程序处理'].Contains('没有收到提交成功')) "$name false confirmation" }
    if ($name -in 'cancelled-bubble','plain-cancelled') { Assert-Case ($s['程序处理'].Contains('没有可核对')) "$name false speech" }
    if ($name -in 'query-reaction','plain-speech') {
        Assert-Case ($s['那时对方说'].原话 -ceq $reaction -and $s['紧接着对方说'].原话 -ceq $clarification) "$name reaction not centered"
        Assert-Case ($s['你当时在气泡里说'].原话 -ceq $steps[0].reply) "$name prior reply used as answer"
    }
    switch ($name) {
        'query-reaction' { Assert-Case ($s['前一回程序处理'].Contains('emoji_smile_1')) 'lost previous submission' }
        'plain-speech' { Assert-Case ($s['前一回你在气泡里说'].原话 -ceq $item.frame) 'wrong preceding speech' }
        'partial' { Assert-Case ($s['你当时在气泡里说'].原话 -ceq '前半句。') 'partial reply attribution' }
        'small' { Assert-Case (!$s.Contains('随后你在气泡里说') -and !$s.Contains('再后来对方说')) 'record limit bypassed' }
        'other-topic' { Assert-Case ($s['紧接着对方说'].原话 -ceq '电饭锅几点能好？' -and $s['范围'].Contains('只按先后')) 'unsupported relevance' }
        'stop' { Assert-Case ($s['紧接着对方说'].原话 -ceq '今天不想碰纸了。') 'lost stop' }
        'intervening-smile' { Assert-Case ($s['随后程序处理'].Contains('emoji_smile_1') -and !$s.Contains('随后你在气泡里说')) 'invented intervening speech' }
        'repair' { Assert-Case ($s['前一回你在气泡里说'].原话 -ceq '是南门那家？' -and $s['紧接着对方说'].原话.Contains('针脚')) 'lost clue or correction' }
    }
}
if ($DemoPath) { $results|ConvertTo-Json -Depth 24|Set-Content -LiteralPath $DemoPath -Encoding utf8 }
if ($BeforeFeedback) { Write-Output "Recorded $($results.Count) earlier scenes" }
else { Write-Output "PASS $($cases.Count) sequence fixtures" }
