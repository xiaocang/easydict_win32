var retainedChunk;

function translate(query, completion) {
    if (query.text === 'read-retained-chunk') {
        completion({
            result: {
                from: query.detectFrom,
                to: query.to,
                toParagraphs: [retainedChunk.rawData.toUTF8()]
            }
        });
        return;
    }

    if (query.text === 'cancel-after-stream') {
        $http.streamRequest({
            url: 'https://plugin.invalid/stream',
            method: 'GET',
            streamHandler: function (chunk) {
                retainedChunk = chunk;
            },
            handler: function () {
                $http.request({ url: 'https://plugin.invalid/hold' });
            }
        });
        return;
    }

    var accumulated = '';
    $http.streamRequest({
        url: 'https://plugin.invalid/stream',
        method: 'GET',
        streamHandler: function (chunk) {
            accumulated += chunk.text;
            retainedChunk = chunk;
        },
        handler: function () {
            completion({
                result: {
                    from: query.detectFrom,
                    to: query.to,
                    toParagraphs: [accumulated]
                }
            });
        }
    });
}
